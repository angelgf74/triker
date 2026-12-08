using System.Collections.Concurrent;
using Triker.Api.State;
using Triker.Shared.Dtos;
using Triker.Shared.Models;

namespace Triker.Api.Services;

// Ciclo de vida de las partidas. Toda lectura o cambio de una partida va dentro
// de lock (game.SyncLock): llegan a la vez peticiones HTTP, temporizadores y el
// hub, y sin cerrojo dos "continuar" simultaneos repartian dos rondas seguidas.
// El cerrojo es reentrante (Monitor), asi que un metodo que ya lo tiene puede
// llamar a otro que lo vuelve a pedir.
//
// Los snapshots se piden dentro del cerrojo: GamePersistenceService serializa
// en el acto y escribe despues, asi que el JSON nunca mezcla dos estados.
public partial class GameService(
    DeckService deckService,
    ScoringService scoringService,
    BotService botService,
    GamePersistenceService persistence,
    ILogger<GameService> logger)
{
    private const int HandSize = 5;

    public static readonly TimeSpan FinishedGameTtl = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ActiveGameTtl   = TimeSpan.FromHours(2);

    // Plazo para decidir entre rondas. Mientras nadie ha decidido es largo: no
    // hay nadie esperando. En cuanto un humano quiere seguir, al resto le
    // queda ContinueGrace; un jugador ausente ya no retiene a la mesa 5 minutos.
    // El minuto da margen a quien esta viendo el anuncio tras pulsar
    // «Siguiente ronda», que todavia no ha enviado su decision.
    public static readonly TimeSpan ContinueTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ContinueGrace   = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SpectatorGoneTtl = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<Guid, GameState> _games = new();
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    public List<GameSummaryDto> ListGames()
    {
        var list = new List<GameSummaryDto>();
        var now = DateTimeOffset.UtcNow;
        foreach (var g in _games.Values)
        {
            lock (g.SyncLock)
            {
                if (g.Status == GameStatus.Waiting || g.Status == GameStatus.Playing)
                    list.Add(ToSummary(g, now));
            }
        }
        return list;
    }

    // Null si ya hay demasiadas partidas abiertas (el controlador responde 503).
    public (GameState game, PlayerState player)? CreateGame(string gameName, string playerName, int targetWins = 0, bool isPrivate = false, int bots = 0, string? creatorIp = null, ModoJuego modo = ModoJuego.Estandar)
    {
        if (_games.Count >= Limites.PartidasMaximas) return null;
        if (creatorIp != null && OpenGamesFrom(creatorIp) >= Limites.PartidasPorIp) return null;
        if (!Enum.IsDefined(modo)) modo = ModoJuego.Estandar;

        var game = new GameState
        {
            Name = gameName,
            CreatorIp = creatorIp,
            Modo = modo,
            // Con apuestas la partida acaba cuando solo queda uno con fichas:
            // no hay meta de victorias.
            TargetWins = modo == ModoJuego.Apuestas ? 0 : Math.Clamp(targetWins, 0, Limites.MetaMaxima),
            IsPrivate = isPrivate,
            AccessCode = isPrivate ? Limites.NuevoCodigo() : null
        };
        var player = new PlayerState { Name = playerName, Token = Limites.NuevoToken() };
        game.CreatorId = player.Id;
        game.Players.Add(player);

        // "Jugar ahora": con bots la mesa no pasa por la sala de espera, se
        // reparte en el acto y empieza el creador.
        var conBots = Math.Clamp(bots, 0, game.MaxPlayers - 1);
        for (int i = 0; i < conBots; i++)
        {
            var (name, personality) = botService.PickBot(game.Players.Select(p => p.Name));
            game.Players.Add(new PlayerState { Name = name, IsBot = true, Personality = personality });
        }

        lock (game.SyncLock)
        {
            _games[game.Id] = game;
            if (conBots > 0) StartGameLocked(game);   // guarda al terminar
            else _ = persistence.SaveAsync(game);
        }
        // Modo y bots van en el log para poder contar con srv logs cuánto se juega a cada
        // modo: no hay otra estadística de partidas.
        logger.LogInformation("Game created: {GameId} '{GameName}' by '{Player}' (modo={Modo}, bots={Bots}, target={Target}, private={Private})",
            game.Id, gameName, playerName, game.Modo, conBots, game.TargetWins == 0 ? "∞" : game.TargetWins.ToString(), isPrivate);
        return (game, player);
    }

    public enum JoinResult { Ok, NotFound, NotWaiting, Full, WrongCode }

    public (JoinResult result, GameState? game, PlayerState? player) JoinGame(Guid gameId, string playerName, string? accessCode = null)
    {
        if (!_games.TryGetValue(gameId, out var game)) return (JoinResult.NotFound, null, null);

        lock (game.SyncLock)
        {
            if (game.Status != GameStatus.Waiting) return (JoinResult.NotWaiting, null, null);
            if (game.Players.Count >= game.MaxPlayers) return (JoinResult.Full, null, null);
            if (game.IsPrivate && !string.Equals(game.AccessCode, accessCode?.Trim(), StringComparison.Ordinal))
                return (JoinResult.WrongCode, null, null);

            var player = new PlayerState { Name = playerName, Token = Limites.NuevoToken() };
            game.Players.Add(player);
            game.LastActivityAt = DateTimeOffset.UtcNow;
            logger.LogInformation("Player '{Player}' joined game {GameId} ({Count}/{Max})",
                playerName, gameId, game.Players.Count, game.MaxPlayers);

            if (game.Players.Count >= game.MaxPlayers)
                StartGameLocked(game);
            else
                _ = persistence.SaveAsync(game);

            return (JoinResult.Ok, game, player);
        }
    }

    public bool StartGame(Guid gameId, Guid requesterId)
    {
        if (!_games.TryGetValue(gameId, out var game)) return false;
        lock (game.SyncLock)
        {
            if (game.CreatorId != requesterId) return false;
            if (game.Status != GameStatus.Waiting || game.Players.Count < 2) return false;
            StartGameLocked(game);
            return true;
        }
    }

    public GameState? GetGame(Guid gameId)
        => _games.GetValueOrDefault(gameId);

    public IReadOnlyList<GameState> AllGames() => [.. _games.Values];

    // ── Identidad ───────────────────────────────────────────────────────────
    // El id es publico; el token, secreto. Los bots no tienen token y nadie
    // puede actuar por ellos desde fuera.

    public bool IsPlayer(GameState game, Guid playerId, string? token)
    {
        lock (game.SyncLock)
        {
            var p = game.Players.FirstOrDefault(x => x.Id == playerId);
            return p is { IsBot: false, HasLeft: false } && Limites.MismoToken(p.Token, token);
        }
    }

    public bool IsSpectator(GameState game, Guid spectatorId, string? token)
    {
        lock (game.SyncLock)
        {
            var s = game.Spectators.FirstOrDefault(x => x.Id == spectatorId);
            return s != null && Limites.MismoToken(s.Token, token);
        }
    }

    public bool ConnectPlayer(GameState game, Guid playerId, string? token, string connectionId)
    {
        lock (game.SyncLock)
        {
            if (!IsPlayer(game, playerId, token)) return false;
            game.Players.First(p => p.Id == playerId).ConnectionId = connectionId;
            RefreshEmptySinceLocked(game);
            return true;
        }
    }

    public bool ConnectSpectator(GameState game, Guid spectatorId, string? token, string connectionId)
    {
        lock (game.SyncLock)
        {
            if (!IsSpectator(game, spectatorId, token)) return false;
            var s = game.Spectators.First(x => x.Id == spectatorId);
            s.ConnectionId = connectionId;
            s.DisconnectedAt = null;
            return true;
        }
    }

    // ── Juego ───────────────────────────────────────────────────────────────

    public bool SubmitDiscard(Guid gameId, Guid playerId, List<Guid> cardIds)
    {
        if (!_games.TryGetValue(gameId, out var game)) return false;

        lock (game.SyncLock)
        {
            var player = game.Players.FirstOrDefault(p => p.Id == playerId);
            if (player == null || game.Status != GameStatus.Playing) return false;
            if (game.Fase != FaseRonda.Descarte) return false;
            if (game.CurrentTurnPlayer?.Id != playerId) return false;
            if (player.TurnStatus == PlayerTurnStatus.Ready) return false;

            player.Discarded = player.Hand.Where(c => cardIds.Contains(c.Id)).ToList();
            player.Hand      = player.Hand.Where(c => !cardIds.Contains(c.Id)).ToList();

            var (drawn, remaining) = deckService.Draw(game.Deck, game.DiscardPile, player.Discarded.Count);
            player.Hand.AddRange(drawn);
            game.Deck = remaining;
            game.DiscardPile.AddRange(player.Discarded);

            player.TurnStatus = PlayerTurnStatus.Ready;
            game.LastActivityAt = DateTimeOffset.UtcNow;
            logger.LogDebug("Player '{Player}' discarded {Count} cards in game {GameId}",
                player.Name, player.Discarded.Count, gameId);

            // Pasa al siguiente que tenga que jugar; al acabar la vuelta, a la
            // fase siguiente o a revelar.
            AvanzarTurnoLocked(game);

            _ = persistence.SaveAsync(game);
            return true;
        }
    }

    // Reparte medallas y deja la partida en Finished. Solo actua en Revealing:
    // si dos hilos llegan a la vez, el segundo recibe null y no vuelve a contar
    // las medallas de la ronda.
    public List<HandResultDto>? GetRevealedHands(Guid gameId)
    {
        if (!_games.TryGetValue(gameId, out var game)) return null;

        lock (game.SyncLock)
        {
            if (game.Status != GameStatus.Revealing) return null;
            if (game.Modo == ModoJuego.Apuestas) return RevelarApuestasLocked(game);

            // Quien salio a mitad de ronda sale ahora de la lista: su mano no
            // cuenta ni se lleva medalla.
            if (game.Players.RemoveAll(p => p.HasLeft) > 0)
                InheritCreatorLocked(game);

            var results = game.Players
                .Select(p => scoringService.EvaluateHand(p.Id, p.Name, p.Hand))
                .OrderByDescending(r => r.HandRank)
                .ToList();

            // El puesto es "cuantos tienen mejor jugada, mas uno": con la misma
            // jugada se comparte (1º, 1º, 3º). Antes era el orden en la lista
            // y a dos empatados en cabeza les tocaba 1 y 2, con las medallas
            // (que ya contaban asi) diciendo otra cosa.
            foreach (var result in results)
                result.Rank = results.Count(r => r.HandRank > result.HandRank) + 1;

            foreach (var result in results)
            {
                var player = game.Players.FirstOrDefault(p => p.Id == result.PlayerId);
                if (player == null) continue;
                int pos = result.Rank;
                if (pos == 1) player.Wins++;
                else if (pos == 2) player.Seconds++;
                else if (pos == 3) player.Thirds++;
            }

            // Los bots siempre siguen: asi el "x/y quieren continuar" cuenta
            // solo lo que falta decidir, que es lo de los humanos.
            foreach (var bot in game.Players.Where(p => p.IsBot))
                bot.WantsToContinue = true;

            game.LastResults = results;
            game.Status = GameStatus.Finished;
            game.LastActivityAt = DateTimeOffset.UtcNow;
            game.ContinueDeadline = DateTimeOffset.UtcNow + ContinueTimeout;

            if (game.TargetWins > 0 && game.Players.Any(p => p.Wins >= game.TargetWins))
            {
                game.GameOver = true;
                logger.LogInformation("Game {GameId} over — target {Target} wins reached", gameId, game.TargetWins);
            }

            logger.LogInformation("Game {GameId} round {Round} finished. Winner: '{Winner}' ({Hand})",
                gameId, game.RoundNumber,
                string.Join("', '", results.Where(r => r.Rank == 1).Select(r => r.PlayerName)), results[0].HandName);

            _ = persistence.SaveAsync(game);
            return results;
        }
    }

    // Seguir o dejar la mesa al acabar la ronda. Dejarla saca al jugador en el
    // acto: antes solo se marcaba y los demas esperaban los 5 minutos del
    // temporizador de fin de ronda.
    public bool SetContinue(Guid gameId, Guid playerId, bool wantsToContinue)
    {
        if (!_games.TryGetValue(gameId, out var game)) return false;

        lock (game.SyncLock)
        {
            var player = game.Players.FirstOrDefault(p => p.Id == playerId);
            if (player == null || player.IsBot || game.Status != GameStatus.Finished) return false;

            game.LastActivityAt = DateTimeOffset.UtcNow;

            if (!wantsToContinue)
            {
                logger.LogInformation("Player '{Player}' left game {GameId}", player.Name, gameId);
                RemoveFromFinishedLocked(game, player);
                return true;
            }

            player.WantsToContinue = true;
            // Ya hay alguien esperando: el resto no dispone de todo el plazo
            // largo. Solo se acorta; quien decide despues no lo alarga. Con la
            // partida acabada no hay ronda que esperar.
            var corto = DateTimeOffset.UtcNow + ContinueGrace;
            if (!game.GameOver && (game.ContinueDeadline is null || game.ContinueDeadline > corto))
                game.ContinueDeadline = corto;
            AfterContinueDecisionLocked(game);
            return true;
        }
    }

    // Para el temporizador de fin de ronda (InactivityService): null si la
    // partida no esta entre rondas.
    public DateTimeOffset? ContinueDeadlineOf(Guid gameId)
    {
        if (!_games.TryGetValue(gameId, out var game)) return null;
        lock (game.SyncLock)
            return game.Status == GameStatus.Finished ? game.ContinueDeadline : null;
    }

    // El temporizador de fin de ronda saca de una vez a todos los humanos que
    // no han decidido y devuelve quienes eran, para avisarles. De uno en uno
    // no vale: al sacar al primero la mesa podia volver a la sala de espera y
    // el resto se quedaba dentro, avisado ya de que le habian sacado.
    public List<(Guid Id, string? ConnectionId)> RemoveUndecidedPlayers(Guid gameId)
    {
        if (!_games.TryGetValue(gameId, out var game)) return [];

        lock (game.SyncLock)
        {
            if (game.Status != GameStatus.Finished) return [];
            var undecided = game.Players.Where(p => !p.IsBot && !p.WantsToContinue).ToList();
            if (undecided.Count == 0) return [];

            logger.LogInformation("Removing {Count} undecided player(s) from game {GameId}", undecided.Count, gameId);
            RemoveFromFinishedLocked(game, undecided);
            return undecided.Select(p => (p.Id, p.ConnectionId)).ToList();
        }
    }

    private void RemoveFromFinishedLocked(GameState game, PlayerState player)
        => RemoveFromFinishedLocked(game, [player]);

    private void RemoveFromFinishedLocked(GameState game, List<PlayerState> leaving)
    {
        foreach (var p in leaving) game.Players.Remove(p);
        RefreshEmptySinceLocked(game);
        game.LastActivityAt = DateTimeOffset.UtcNow;

        if (CloseIfNoHumansLocked(game)) return;
        InheritCreatorLocked(game);
        AfterContinueDecisionLocked(game);
    }

    // Sin humanos (los que han salido a mitad de ronda no cuentan) no hay
    // partida: se cierra y se borra su snapshot.
    private bool CloseIfNoHumansLocked(GameState game)
    {
        if (game.Players.Any(p => !p.IsBot && !p.HasLeft)) return false;

        _games.TryRemove(game.Id, out _);
        _ = persistence.DeleteAsync(game.Id);
        logger.LogInformation("Game {GameId} closed (no human players remaining)", game.Id);
        return true;
    }

    // El creador es quien puede añadir bots e iniciar si la mesa vuelve a la
    // sala de espera; si ya no esta, hereda el puesto el primer humano.
    private static void InheritCreatorLocked(GameState game)
    {
        if (game.Players.Any(p => p.Id == game.CreatorId && !p.HasLeft)) return;
        var heir = game.Players.FirstOrDefault(p => !p.IsBot && !p.HasLeft);
        if (heir != null) game.CreatorId = heir.Id;
    }

    private void AfterContinueDecisionLocked(GameState game)
    {
        // Con apuestas, si alguien se ha ido entre rondas puede quedar un solo
        // jugador con fichas, o ningun humano: la partida termina ahi.
        if (game.Modo == ModoJuego.Apuestas && !game.GameOver)
            ComprobarFinApuestasLocked(game);

        if (game.GameOver)
        {
            _ = persistence.SaveAsync(game);
            return;
        }

        // Con un solo jugador no hay partida: vuelve a la sala de espera, donde
        // puede invitar a alguien o añadir bots. Antes repartia una ronda en
        // solitario que ganaba siempre.
        if (game.Players.Count < 2)
        {
            BackToWaitingLocked(game);
            return;
        }

        if (game.Players.All(p => p.WantsToContinue))
            StartNewRoundLocked(game);
        else
            _ = persistence.SaveAsync(game);
    }

    private void BackToWaitingLocked(GameState game)
    {
        game.Status = GameStatus.Waiting;
        // La ronda siguiente lleva numero nuevo: RoundNumber es tambien el
        // numero de rondas jugadas con que se calculan los porcentajes.
        game.RoundNumber++;
        game.LastResults = null;
        game.CurrentTurnIndex = 0;
        game.StartPlayerIndex = 0;
        game.TurnDeadline = null;
        game.ContinueDeadline = null;
        foreach (var p in game.Players)
        {
            p.Hand = [];
            p.Discarded = [];
            p.TurnStatus = PlayerTurnStatus.Thinking;
            p.WantsToContinue = false;
            p.TurnTimedOut = false;
        }
        logger.LogInformation("Game {GameId} back to waiting room (not enough players)", game.Id);
        _ = persistence.SaveAsync(game);
    }

    // Salir de la mesa en cualquier momento.
    //   - Sala de espera o ronda terminada: sale de la lista en el acto.
    //   - A mitad de ronda: queda marcado (HasLeft) y sigue en la lista hasta
    //     revelar. El turno es un contador sobre esa lista (CurrentTurnIndex)
    //     y quitarle cambiaria a quien le toca. Su asiento deja de valer, su
    //     turno se pasa solo y su mano no cuenta.
    public bool LeaveGame(Guid gameId, Guid playerId)
    {
        if (!_games.TryGetValue(gameId, out var game)) return false;

        lock (game.SyncLock)
        {
            var player = game.Players.FirstOrDefault(p => p.Id == playerId);
            if (player is null or { IsBot: true } or { HasLeft: true }) return false;

            logger.LogInformation("Player '{Player}' left game {GameId} ({Status})", player.Name, gameId, game.Status);
            game.LastActivityAt = DateTimeOffset.UtcNow;

            switch (game.Status)
            {
                case GameStatus.Waiting:
                    game.Players.Remove(player);
                    RefreshEmptySinceLocked(game);
                    if (CloseIfNoHumansLocked(game)) return true;
                    InheritCreatorLocked(game);
                    _ = persistence.SaveAsync(game);
                    return true;

                case GameStatus.Finished:
                    RemoveFromFinishedLocked(game, player);
                    return true;

                default: // Playing o Revealing
                    player.HasLeft = true;
                    player.ConnectionId = null;   // ya no recibe el estado (lleva su mano)
                    RefreshEmptySinceLocked(game);
                    if (CloseIfNoHumansLocked(game)) return true;
                    if (game.Status == GameStatus.Playing && game.Modo == ModoJuego.Apuestas)
                    {
                        // Cuenta como retirarse: lo que puso se queda en el
                        // bote. Si era su turno, pasa al siguiente; si no, puede
                        // que ya solo quede uno o que nadie deba igualar.
                        player.TurnStatus = PlayerTurnStatus.Ready;
                        if (game.CurrentTurnPlayer?.Id == playerId) AvanzarTurnoLocked(game);
                        else SaltarTurnosLocked(game);
                        _ = persistence.SaveAsync(game);
                    }
                    else if (game.Status == GameStatus.Playing && game.CurrentTurnPlayer?.Id == playerId)
                        SubmitDiscard(gameId, playerId, []);   // pasa y guarda
                    else
                        _ = persistence.SaveAsync(game);
                    return true;
            }
        }
    }

    public GameState? AddBot(Guid gameId, Guid requesterId)
    {
        if (!_games.TryGetValue(gameId, out var game)) return null;

        lock (game.SyncLock)
        {
            if (game.CreatorId != requesterId) return null;
            if (game.Status != GameStatus.Waiting) return null;
            if (game.Players.Count >= game.MaxPlayers) return null;

            var (name, personality) = botService.PickBot(game.Players.Select(p => p.Name));
            game.Players.Add(new PlayerState { Name = name, IsBot = true, Personality = personality });
            game.LastActivityAt = DateTimeOffset.UtcNow;
            logger.LogDebug("Bot '{Name}' ({Personality}) added to game {GameId}", name, personality, gameId);
            _ = persistence.SaveAsync(game);
            return game;
        }
    }

    public bool ProcessBotTurn(Guid gameId)
    {
        if (!_games.TryGetValue(gameId, out var game)) return false;

        lock (game.SyncLock)
        {
            var player = game.CurrentTurnPlayer;
            if (player == null || !player.IsBot || game.Status != GameStatus.Playing) return false;

            if (EsFaseDeApuesta(game)) return ApuestaDeBotLocked(game, player);

            // Si la estrategia falla, el bot pasa: mejor eso que dejar la mesa
            // parada para siempre en su turno.
            List<Guid> discardIds;
            try { discardIds = botService.ChooseDiscards(player.Hand, player.Personality); }
            catch (Exception ex)
            {
                logger.LogError(ex, "Bot '{Bot}' failed to choose discards in game {GameId}; passing", player.Name, gameId);
                discardIds = [];
            }
            return SubmitDiscard(gameId, player.Id, discardIds);
        }
    }

    // ── Espectadores ────────────────────────────────────────────────────────

    public enum SpectateResult { Ok, NotFound, GameOver, WrongCode, Full }

    public (SpectateResult result, GameState? game, SpectatorState? spectator) AddSpectator(Guid gameId, string name, string? accessCode)
    {
        if (!_games.TryGetValue(gameId, out var game)) return (SpectateResult.NotFound, null, null);

        lock (game.SyncLock)
        {
            if (game.Status == GameStatus.Finished && game.GameOver) return (SpectateResult.GameOver, null, null);
            if (game.IsPrivate && !string.Equals(game.AccessCode, accessCode?.Trim(), StringComparison.Ordinal))
                return (SpectateResult.WrongCode, null, null);
            if (game.Spectators.Count >= Limites.EspectadoresMaximos) return (SpectateResult.Full, null, null);

            var spectator = new SpectatorState { Name = name, Token = Limites.NuevoToken() };
            game.Spectators.Add(spectator);
            game.LastActivityAt = DateTimeOffset.UtcNow;
            logger.LogInformation("Spectator '{Name}' joined game {GameId} (total spectators: {Count})",
                spectator.Name, gameId, game.Spectators.Count);
            return (SpectateResult.Ok, game, spectator);
        }
    }

    public bool RemoveSpectator(Guid gameId, Guid spectatorId)
    {
        if (!_games.TryGetValue(gameId, out var game)) return false;

        lock (game.SyncLock)
        {
            var s = game.Spectators.FirstOrDefault(x => x.Id == spectatorId);
            if (s == null) return false;
            game.Spectators.Remove(s);
            logger.LogInformation("Spectator '{Name}' left game {GameId}", s.Name, gameId);
            return true;
        }
    }

    // Solo si la conexion que se cae es la que tiene apuntada: con la
    // reconexion automatica la nueva puede registrarse antes de que el
    // servidor note que la vieja se cerro.
    public Guid? MarkSpectatorDisconnected(string connectionId)
    {
        foreach (var game in _games.Values)
        {
            lock (game.SyncLock)
            {
                var s = game.Spectators.FirstOrDefault(x => x.ConnectionId == connectionId);
                if (s == null) continue;
                s.ConnectionId = null;
                s.DisconnectedAt = DateTimeOffset.UtcNow;
                return game.Id;
            }
        }
        return null;
    }

    // ── Salas sin nadie conectado ───────────────────────────────────────────
    // Cerrar la pestaña no avisa a la API: lo unico que se sabe es que la
    // conexion del hub se cayo. Una sala de espera sin ningun humano conectado
    // deja de listarse pasado EmptyRoomGrace (da tiempo a recargar o
    // reconectar) y se cierra pasado EmptyRoomTtl. El margen largo es a
    // proposito: quien manda la invitacion y bloquea el movil mientras le
    // contestan tambien esta "desconectado".

    public static readonly TimeSpan EmptyRoomGrace = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan EmptyRoomTtl   = TimeSpan.FromMinutes(30);

    // Solo si la conexion que se cae es la que tiene apuntada (ver
    // MarkSpectatorDisconnected).
    public void MarkPlayerDisconnected(string connectionId)
    {
        foreach (var game in _games.Values)
        {
            lock (game.SyncLock)
            {
                var p = game.Players.FirstOrDefault(x => x.ConnectionId == connectionId);
                if (p == null) continue;
                p.ConnectionId = null;
                RefreshEmptySinceLocked(game);
                return;
            }
        }
    }

    public bool IsUnattended(GameState game)
    {
        lock (game.SyncLock) return IsUnattendedLocked(game, DateTimeOffset.UtcNow);
    }

    private static bool IsUnattendedLocked(GameState game, DateTimeOffset now)
        => game.Status == GameStatus.Waiting && game.EmptySince is { } since && now - since > EmptyRoomGrace;

    // Tras cualquier cambio en quien esta sentado o conectado.
    private static void RefreshEmptySinceLocked(GameState game)
    {
        if (game.Players.Any(p => !p.IsBot && !p.HasLeft && p.ConnectionId != null)) game.EmptySince = null;
        else game.EmptySince ??= DateTimeOffset.UtcNow;
    }

    // ── Reacciones ──────────────────────────────────────────────────────────

    public static readonly HashSet<string> AllowedReactionEmojis = new() { "👍", "❤️", "😂", "😮", "😢", "🎉" };
    private static readonly TimeSpan ReactionCooldown = TimeSpan.FromMilliseconds(1500);

    public ChatReactionDto? SendReaction(Guid gameId, Guid playerId, string emoji)
    {
        if (!_games.TryGetValue(gameId, out var game)) return null;
        if (!AllowedReactionEmojis.Contains(emoji)) return null;

        lock (game.SyncLock)
        {
            var player = game.Players.FirstOrDefault(p => p.Id == playerId);
            if (player == null) return null;

            var now = DateTimeOffset.UtcNow;
            if (now - player.LastReactionAt < ReactionCooldown) return null;
            player.LastReactionAt = now;

            return new ChatReactionDto
            {
                PlayerId = player.Id,
                PlayerName = player.Name,
                Emoji = emoji
            };
        }
    }

    // ── Limpieza y persistencia ─────────────────────────────────────────────

    // Una partida caduca por inactividad y, si es una sala de espera, tambien
    // por llevar EmptyRoomTtl sin nadie conectado. En juego no: ahi el
    // temporizador de turno juega por los ausentes y el de fin de ronda los
    // saca, y una mesa sin humanos se cierra sola.
    private static bool IsStale(GameState g, DateTimeOffset now)
    {
        if (g.Status == GameStatus.Waiting && g.EmptySince is { } since && now - since > EmptyRoomTtl) return true;
        return g.Status == GameStatus.Finished
            ? (now - g.LastActivityAt) > FinishedGameTtl
            : (now - g.LastActivityAt) > ActiveGameTtl;
    }

    // Devuelve tambien si la lista del lobby ha cambiado sin que nadie hiciera
    // nada (una partida cerrada, o una sala que acaba de cruzar el margen y
    // deja de listarse), para que quien llama avise a los que la estan viendo.
    public (int Removed, bool LobbyChanged) CleanupStaleGames(DateTimeOffset now)
    {
        var stale = new List<Guid>();
        var hidden = false;

        foreach (var g in _games.Values)
        {
            lock (g.SyncLock)
            {
                if (IsStale(g, now)) { stale.Add(g.Id); continue; }
                g.Spectators.RemoveAll(s => s.ConnectionId == null
                    && s.DisconnectedAt is { } at && now - at > SpectatorGoneTtl);

                if (g.Status == GameStatus.Waiting && g.EmptySince + EmptyRoomGrace is { } hiddenAt
                    && hiddenAt > _lastCleanup && hiddenAt <= now)
                    hidden = true;
            }
        }
        _lastCleanup = now;

        foreach (var id in stale)
            _games.TryRemove(id, out _);

        if (stale.Count > 0)
            _ = persistence.DeleteManyAsync(stale);

        return (stale.Count, stale.Count > 0 || hidden);
    }

    // Devuelve las partidas restauradas para que InactivityService retome sus
    // temporizadores y bots (ver Program.cs).
    public async Task<IReadOnlyList<GameState>> LoadFromPersistenceAsync()
    {
        var games = await persistence.LoadAllAsync();
        var (restored, discarded) = RestoreGames(games, DateTimeOffset.UtcNow);

        if (discarded.Count > 0)
            await persistence.DeleteManyAsync(discarded);

        if (restored.Count > 0 || discarded.Count > 0)
            logger.LogInformation("Restored {Restored} game(s) from persistence, discarded {Discarded}",
                restored.Count, discarded.Count);
        return restored;
    }

    // Se restauran tambien las partidas en Finished: antes se tiraban, y cada
    // despliegue cerraba las mesas que estaban entre dos rondas. Se descartan
    // (y se borran de la base) las caducadas y las guardadas antes de que los
    // jugadores tuvieran token, en las que ya nadie podria identificarse.
    public (List<GameState> restored, List<Guid> discarded) RestoreGames(IEnumerable<GameState> games, DateTimeOffset now)
    {
        var restored = new List<GameState>();
        var discarded = new List<Guid>();

        foreach (var game in games)
        {
            var legacy = game.Players.Any(p => !p.IsBot && string.IsNullOrEmpty(p.Token));
            if (IsStale(game, now) || legacy)
            {
                discarded.Add(game.Id);
                continue;
            }

            // Las conexiones no sobreviven al reinicio: los clientes vuelven
            // a entrar con GameHub.Entrar. Los espectadores, a pedir sitio.
            foreach (var p in game.Players) p.ConnectionId = null;
            game.EmptySince = now;
            game.Spectators.Clear();
            // InactivityService vuelve a armar el temporizador.
            game.TurnDeadline = null;
            // Entre rondas el plazo empieza de nuevo: el guardado puede haber
            // vencido con la API parada, y eso echaria a quien iba a pulsar.
            game.ContinueDeadline = game.Status != GameStatus.Finished ? null
                : now + (game.Players.Any(p => !p.IsBot && !p.Eliminado && p.WantsToContinue) && !game.GameOver ? ContinueGrace : ContinueTimeout);

            _games[game.Id] = game;
            restored.Add(game);
        }

        return (restored, discarded);
    }

    // ── DTOs ────────────────────────────────────────────────────────────────

    public GameStateDto ToDto(GameState game, Guid? forPlayerId = null, bool isSpectator = false)
    {
        lock (game.SyncLock)
        {
            return new GameStateDto
            {
                Id = game.Id,
                Name = game.Name,
                Status = game.Status,
                DeckSize = game.Deck.Count,
                CurrentTurnIndex = game.CurrentTurnIndex % Math.Max(1, game.Players.Count),
                CreatorId = game.CreatorId,
                N = game.N,
                RoundNumber = game.RoundNumber,
                MyPlayerId = forPlayerId,
                TurnDeadline = game.TurnDeadline,
                ContinueDeadline = game.Status == GameStatus.Finished ? game.ContinueDeadline : null,
                TargetWins = game.TargetWins,
                GameOver = game.GameOver,
                IsPrivate = game.IsPrivate,
                AccessCode = forPlayerId.HasValue && game.Players.Any(p => p.Id == forPlayerId.Value)
                    ? game.AccessCode
                    : null,
                Spectators = game.Spectators
                    .Where(s => s.ConnectionId != null)
                    .Select(s => new SpectatorDto { Id = s.Id, Name = s.Name }).ToList(),
                IAmSpectator = isSpectator,
                Results = game.Status == GameStatus.Finished ? game.LastResults : null,
                Modo = game.Modo,
                Fase = game.Fase,
                Bote = game.Bote,
                Ante = game.Modo == ModoJuego.Apuestas ? ReglasApuestas.Ante(game.RoundNumber) : 0,
                RondasParaSubirAnte = game.Modo == ModoJuego.Apuestas ? ReglasApuestas.RondasParaSubir(game.RoundNumber) : 0,
                ApuestaMayor = EsFaseDeApuesta(game) ? ApuestaMayorLocked(game) : 0,
                TopeApuesta = EsFaseDeApuesta(game) ? TopeLocked(game) : 0,
                SubidaMinima = EsFaseDeApuesta(game) ? SubidaMinimaLocked(game) : 0,
                SePuedeSubir = PuedeSubirLocked(game),
                GanoSinEnsenar = game.GanoSinEnsenar,
                Players = game.Players.Select(p => new PlayerDto
                {
                    Id = p.Id,
                    Name = p.Name,
                    HandSize = p.Hand.Count,
                    DiscardCount = p.Discarded.Count,
                    TurnStatus = p.TurnStatus,
                    IsCurrentTurn = game.Status == GameStatus.Playing && game.CurrentTurnPlayer?.Id == p.Id,
                    WantsToContinue = p.WantsToContinue,
                    IsBot = p.IsBot,
                    Wins = p.Wins,
                    Seconds = p.Seconds,
                    Thirds = p.Thirds,
                    TurnTimedOut = p.TurnTimedOut,
                    HasLeft = p.HasLeft,
                    Hand = (forPlayerId == p.Id || ManoALaVistaLocked(game, p))
                        ? p.Hand.Select(c => new CardDto { Id = c.Id, Letter = c.Letter, Figure = c.Figure, Color = c.Color }).ToList()
                        : [],
                    Play = (forPlayerId == p.Id && game.Status == GameStatus.Playing && p.Hand.Count > 0)
                        ? scoringService.EvaluateHand(p.Id, p.Name, p.Hand)
                        : null,
                    Fichas = p.Fichas,
                    ApuestaFase = p.ApuestaFase,
                    Aportado = p.Aportado,
                    Retirado = p.Retirado,
                    Eliminado = p.Eliminado,
                    UltimaAccion = p.UltimaAccion,
                    GanadoRonda = p.GanadoRonda,
                    Puesto = p.Puesto
                }).ToList()
            };
        }
    }

    // Un estado por conexion, armado dentro del cerrojo: recorrer
    // game.Players fuera de el podia romper si alguien entraba o salia a la vez.
    public List<(string connectionId, GameStateDto state)> PersonalizedStates(GameState game)
    {
        lock (game.SyncLock)
        {
            var list = new List<(string, GameStateDto)>();
            foreach (var p in game.Players)
                if (p.ConnectionId != null)
                    list.Add((p.ConnectionId, ToDto(game, p.Id)));

            var watching = game.Spectators.Where(s => s.ConnectionId != null).ToList();
            if (watching.Count > 0)
            {
                var dto = ToDto(game, forPlayerId: null, isSpectator: true);
                foreach (var s in watching)
                    list.Add((s.ConnectionId!, dto));
            }
            return list;
        }
    }

    // Partidas abiertas creadas desde esa IP. CreatorIp se fija al crear y no
    // cambia, asi que se lee sin el cerrojo de cada partida. Cuenta mientras la
    // partida exista, siga o no en ella quien la creo.
    public int OpenGamesFrom(string ip) => _games.Values.Count(g => g.CreatorIp == ip);

    // ── Para InactivityService ──────────────────────────────────────────────
    // Los temporizadores y el bucle de los bots corren en sus propios hilos.
    // Todo lo que necesitan del estado lo piden aqui, bajo el cerrojo: fuera
    // de el, GameState.CurrentTurnPlayer mira la lista de jugadores dos veces
    // (el recuento y el indice) y otro hilo puede quitar uno entre medias.

    // De quien es el turno. PlayerId es null si la partida no esta en juego.
    // BotsInARow: cuantos bots van a jugar seguidos desde el turno actual (0 si
    // le toca a un humano); de eso depende su ritmo (BotPacing).
    public readonly record struct TurnInfo(GameStatus Status, Guid? PlayerId, bool IsBot, string? Name, int BotsInARow = 0);

    public TurnInfo? TurnOf(Guid gameId)
    {
        if (!_games.TryGetValue(gameId, out var game)) return null;

        lock (game.SyncLock)
        {
            var player = game.Status == GameStatus.Playing ? game.CurrentTurnPlayer : null;
            return new TurnInfo(game.Status, player?.Id, player?.IsBot == true, player?.Name,
                player == null ? 0 : BotsInARowLocked(game));
        }
    }

    // Desde el turno actual hasta el primer humano que aun tiene que jugar o
    // el final de la vuelta. Quien no juega (salio a mitad de ronda, se retiro
    // o esta eliminado) no corta la tanda: su turno se salta solo. En una
    // ronda de apuestas es una estimacion: una subida puede abrir la vuelta
    // corta, pero el ritmo se fija al empezar la tanda y basta con eso.
    private static int BotsInARowLocked(GameState game)
    {
        var bots = 0;
        for (var i = game.CurrentTurnIndex; i < FinDeFase(game); i++)
        {
            if (!DebeActuar(game, i)) continue;
            if (!game.Players[i % game.Players.Count].IsBot) break;
            bots++;
        }
        return bots;
    }

    public void SetTurnDeadline(Guid gameId, DateTimeOffset? deadline)
    {
        if (!_games.TryGetValue(gameId, out var game)) return;
        lock (game.SyncLock) game.TurnDeadline = deadline;
    }

    // Turno agotado: el jugador pasa sin descartar y queda marcado
    // (TurnTimedOut), para que encuentre el aviso en los resultados aunque se
    // pierda el del momento. No hace nada si ya no es su turno (un
    // temporizador rezagado). Devuelve su conexion, leida antes de que el
    // turno avance, para avisarle.
    public (bool Passed, string? ConnectionId) PassOnTimeout(Guid gameId, Guid playerId)
    {
        if (!_games.TryGetValue(gameId, out var game)) return (false, null);

        lock (game.SyncLock)
        {
            if (game.Status != GameStatus.Playing) return (false, null);
            var player = game.CurrentTurnPlayer;
            if (player == null || player.Id != playerId) return (false, null);

            var connectionId = player.ConnectionId;
            // La marca va antes del pase: SubmitDiscard guarda la partida, y
            // puesta despues se quedaba fuera de ese guardado.
            player.TurnTimedOut = true;
            // En una ronda de apuestas el jugador iguala (o pasa si no debe
            // nada): asi lo decidio el diseno del modo, para no perder la mano
            // por un despiste. En el descarte, pasa como siempre.
            var hecho = EsFaseDeApuesta(game)
                ? Apostar(gameId, playerId, ApuestaMayorLocked(game) > player.ApuestaFase ? AccionApuesta.Igualar : AccionApuesta.Pasar, 0)
                : SubmitDiscard(gameId, playerId, []);
            if (!hecho)
            {
                player.TurnTimedOut = false;
                return (false, null);
            }
            return (true, connectionId);
        }
    }

    private void StartGameLocked(GameState game)
    {
        game.Deck = deckService.GenerateDeck(game.N);
        game.DiscardPile = [];
        game.LastResults = null;

        foreach (var player in game.Players)
        {
            player.TurnStatus = PlayerTurnStatus.Thinking;
            player.Discarded = [];
            player.WantsToContinue = false;
            player.TurnTimedOut = false;
            // Un eliminado sigue sentado pero ya no recibe cartas.
            if (player.Eliminado)
            {
                player.Hand = [];
                player.TurnStatus = PlayerTurnStatus.Ready;
                player.WantsToContinue = true;
                continue;
            }
            var (drawn, remaining) = deckService.Draw(game.Deck, game.DiscardPile, HandSize);
            player.Hand = drawn;
            game.Deck = remaining;
        }

        if (game.Modo == ModoJuego.Apuestas) PonerAntesLocked(game);

        game.CurrentTurnIndex = game.StartPlayerIndex;
        game.Status = GameStatus.Playing;
        game.LastActivityAt = DateTimeOffset.UtcNow;
        // El que abre la ronda puede estar eliminado: empieza el siguiente.
        SaltarTurnosLocked(game);

        logger.LogInformation("Game {GameId} '{GameName}' round {Round} started with {Count} players (modo={Modo})",
            game.Id, game.Name, game.RoundNumber, game.Players.Count, game.Modo);

        _ = persistence.SaveAsync(game);
    }

    private void StartNewRoundLocked(GameState game)
    {
        game.StartPlayerIndex = (game.StartPlayerIndex + 1) % game.Players.Count;
        game.RoundNumber++;
        game.ContinueDeadline = null;
        StartGameLocked(game);
    }

    private static GameSummaryDto ToSummary(GameState g, DateTimeOffset now) => new()
    {
        Id = g.Id,
        Name = g.Name,
        Status = g.Status,
        PlayerCount = g.Players.Count,
        MaxPlayers = g.MaxPlayers,
        CreatorName = g.Players.FirstOrDefault(p => p.Id == g.CreatorId)?.Name ?? g.Players.FirstOrDefault()?.Name ?? "",
        IsPrivate = g.IsPrivate,
        Unattended = IsUnattendedLocked(g, now),
        Modo = g.Modo
    };
}
