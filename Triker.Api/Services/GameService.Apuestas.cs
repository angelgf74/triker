using Triker.Api.State;
using Triker.Shared.Dtos;
using Triker.Shared.Models;

namespace Triker.Api.Services;

// El turno y el modo Apuestas (reglas en ReglasApuestas).
//
// El turno es un contador (CurrentTurnIndex) que recorre Players desde
// StartPlayerIndex. Una vuelta son Players.Count pasos; el descarte es una
// vuelta y cada ronda de apuestas dos: la vuelta en la que todos hablan y la
// corta, en la que solo actua quien no ha igualado lo mas alto. Quien no tiene
// que actuar en un paso se salta solo. Al acabar las vueltas de una fase se
// pasa a la siguiente (apuesta, descarte, apuesta) o a revelar.
//
// En el modo Estandar todo esto se reduce a lo de siempre: una sola fase de
// descarte de una vuelta, saltando a quien salio a mitad de ronda.
public partial class GameService
{
    public static bool EsFaseDeApuesta(GameState game)
        => game.Modo == ModoJuego.Apuestas && game.Status == GameStatus.Playing && game.Fase != FaseRonda.Descarte;

    // Sigue en la ronda: ni salio, ni esta eliminado, ni se retiro.
    private static bool Participa(PlayerState p) => !p.HasLeft && !p.Eliminado && !p.Retirado;

    private static int FinDeFase(GameState game)
        => game.StartPlayerIndex + game.Players.Count * (EsFaseDeApuesta(game) ? 2 : 1);

    private static bool EnPrimeraVuelta(GameState game)
        => game.CurrentTurnIndex < game.StartPlayerIndex + game.Players.Count;

    private static bool DebeActuar(GameState game, int indice)
    {
        if (game.Players.Count == 0) return false;
        var p = game.Players[indice % game.Players.Count];
        if (!Participa(p)) return false;
        if (indice < game.StartPlayerIndex + game.Players.Count) return true;
        // Vuelta corta: solo quien no ha igualado lo mas alto.
        return EsFaseDeApuesta(game) && p.ApuestaFase < ApuestaMayorLocked(game);
    }

    private static int ApuestaMayorLocked(GameState game)
        => game.Players.Where(Participa).Select(p => p.ApuestaFase).DefaultIfEmpty(0).Max();

    // Hasta donde puede llegar la apuesta de la fase: lo que puede poner en
    // ella, como mucho, el que menos fichas tiene de los que siguen.
    private static int TopeLocked(GameState game)
        => game.Players.Where(Participa).Select(p => p.Fichas + p.ApuestaFase).DefaultIfEmpty(0).Min();

    private static int SubidaMinimaLocked(GameState game)
        => Math.Min(ReglasApuestas.SubidaMinima(game.RoundNumber), Math.Max(0, TopeLocked(game) - ApuestaMayorLocked(game)));

    private static bool PuedeSubirLocked(GameState game)
        => EsFaseDeApuesta(game) && EnPrimeraVuelta(game) && TopeLocked(game) > ApuestaMayorLocked(game);

    // En el modo Estandar todas las manos se ensenan al revelar. Con apuestas,
    // solo las de quienes llegaron a ensenarlas: las de los que se retiraron no
    // se ven nunca, y la de quien gana porque los demas se retiraron tampoco.
    private static bool ManoALaVistaLocked(GameState game, PlayerState p)
    {
        if (game.Status != GameStatus.Revealing && game.Status != GameStatus.Finished) return false;
        if (game.Modo == ModoJuego.Estandar) return true;
        return game.Status == GameStatus.Finished && game.LastResults?.Any(r => r.PlayerId == p.Id) == true;
    }

    // ── Avance del turno ────────────────────────────────────────────────────

    // Tras actuar el jugador del turno.
    private void AvanzarTurnoLocked(GameState game)
    {
        game.CurrentTurnIndex++;
        SaltarTurnosLocked(game);
    }

    // Deja el turno en el siguiente que tenga que actuar, cambiando de fase o
    // pasando a revelar cuando haga falta.
    private void SaltarTurnosLocked(GameState game)
    {
        if (game.Status != GameStatus.Playing || game.Players.Count == 0) return;

        // Una fase por vuelta del bucle: como mucho son tres.
        for (var guarda = 0; guarda < 4; guarda++)
        {
            if (game.Modo == ModoJuego.Apuestas && game.Players.Count(Participa) <= 1)
            {
                PasarARevelarLocked(game);
                return;
            }

            var fin = FinDeFase(game);
            while (game.CurrentTurnIndex < fin && !DebeActuar(game, game.CurrentTurnIndex))
            {
                // Quien salio a mitad de ronda no juega: su turno se da por hecho.
                if (game.CurrentTurnPlayer is { HasLeft: true } ido) ido.TurnStatus = PlayerTurnStatus.Ready;
                game.CurrentTurnIndex++;
            }
            if (game.CurrentTurnIndex < fin) return;

            if (!SiguienteFaseLocked(game))
            {
                PasarARevelarLocked(game);
                return;
            }
        }
    }

    private void PasarARevelarLocked(GameState game)
    {
        game.Status = GameStatus.Revealing;
        logger.LogInformation("Game {GameId} round {Round} revealing hands", game.Id, game.RoundNumber);
    }

    // False si la ronda ha terminado.
    private static bool SiguienteFaseLocked(GameState game)
    {
        if (game.Modo != ModoJuego.Apuestas) return false;

        switch (game.Fase)
        {
            case FaseRonda.PrimeraApuesta:
                game.Fase = FaseRonda.Descarte;
                break;
            case FaseRonda.Descarte:
                game.Fase = FaseRonda.SegundaApuesta;
                foreach (var p in game.Players)
                {
                    p.ApuestaFase = 0;
                    p.UltimaAccion = null;
                }
                break;
            default:
                return false;
        }

        foreach (var p in game.Players.Where(Participa))
            p.TurnStatus = PlayerTurnStatus.Thinking;
        game.CurrentTurnIndex = game.StartPlayerIndex;
        return true;
    }

    // ── Apuestas ────────────────────────────────────────────────────────────

    // Antes de repartir: fichas de salida (la primera vez) y el ante de cada
    // uno al bote. Los que no podian pagarlo ya quedaron eliminados al acabar
    // la ronda anterior.
    private static void PonerAntesLocked(GameState game)
    {
        if (!game.FichasRepartidas)
        {
            foreach (var p in game.Players) p.Fichas = ReglasApuestas.FichasIniciales;
            game.FichasRepartidas = true;
        }

        var ante = ReglasApuestas.Ante(game.RoundNumber);
        game.Bote = 0;
        game.GanoSinEnsenar = false;
        game.Fase = FaseRonda.PrimeraApuesta;

        foreach (var p in game.Players)
        {
            p.Retirado = false;
            p.ApuestaFase = 0;
            p.Aportado = 0;
            p.UltimaAccion = null;
            p.GanadoRonda = 0;
            p.FichasInicio = p.Fichas;
            if (p.Eliminado) continue;

            var pone = Math.Min(ante, p.Fichas);
            p.Fichas -= pone;
            p.Aportado = pone;
            game.Bote += pone;
        }
    }

    public bool Apostar(Guid gameId, Guid playerId, AccionApuesta accion, int cantidad)
    {
        if (!_games.TryGetValue(gameId, out var game)) return false;

        lock (game.SyncLock)
        {
            if (!EsFaseDeApuesta(game)) return false;
            var player = game.CurrentTurnPlayer;
            if (player == null || player.Id != playerId || !Participa(player)) return false;

            if (!ApostarLocked(game, player, accion, cantidad)) return false;

            game.LastActivityAt = DateTimeOffset.UtcNow;
            _ = persistence.SaveAsync(game);
            return true;
        }
    }

    private bool ApostarLocked(GameState game, PlayerState player, AccionApuesta accion, int cantidad)
    {
        var mayor = ApuestaMayorLocked(game);
        var debe = mayor - player.ApuestaFase;
        int pone;

        switch (accion)
        {
            case AccionApuesta.Pasar:
                if (debe != 0) return false;
                pone = 0;
                break;
            case AccionApuesta.Igualar:
                if (debe <= 0) return false;
                pone = debe;
                break;
            case AccionApuesta.Subir:
                if (!PuedeSubirLocked(game)) return false;
                var maxima = TopeLocked(game) - mayor;
                if (cantidad < SubidaMinimaLocked(game) || cantidad > maxima) return false;
                pone = debe + cantidad;
                break;
            case AccionApuesta.Retirarse:
                player.Retirado = true;
                pone = 0;
                break;
            default:
                return false;
        }

        // El tope impide que pase, pero si pasara no se juega con fichas que
        // no existen.
        if (pone > player.Fichas) return false;

        player.Fichas -= pone;
        player.ApuestaFase += pone;
        player.Aportado += pone;
        game.Bote += pone;
        player.UltimaAccion = accion;
        player.TurnStatus = PlayerTurnStatus.Ready;

        logger.LogDebug("Player '{Player}' {Accion} {Pone} in game {GameId} (bote {Bote})",
            player.Name, accion, pone, game.Id, game.Bote);

        AvanzarTurnoLocked(game);
        return true;
    }

    private bool ApuestaDeBotLocked(GameState game, PlayerState bot)
    {
        var mayor = ApuestaMayorLocked(game);
        var situacion = new BotService.SituacionApuesta(
            Fase: game.Fase,
            PorIgualar: mayor - bot.ApuestaFase,
            Bote: game.Bote,
            PuedeSubir: PuedeSubirLocked(game),
            SubidaMinima: SubidaMinimaLocked(game),
            SubidaMaxima: Math.Max(0, TopeLocked(game) - mayor),
            Rivales: game.Players.Count(p => p != bot && Participa(p)),
            DescartesRivales: game.Fase == FaseRonda.SegundaApuesta
                ? game.Players.Where(p => p != bot && Participa(p)).Select(p => p.Discarded.Count).ToList()
                : []);

        (AccionApuesta Accion, int Cantidad) decision;
        try { decision = botService.DecidirApuesta(bot.Hand, bot.Personality, situacion, game.N); }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bot '{Bot}' failed to bet in game {GameId}; calling", bot.Name, game.Id);
            decision = (situacion.PorIgualar > 0 ? AccionApuesta.Igualar : AccionApuesta.Pasar, 0);
        }

        var hecho = ApostarLocked(game, bot, decision.Accion, decision.Cantidad)
            // Si la decision no vale, lo mas neutro: igualar o pasar.
            || ApostarLocked(game, bot, situacion.PorIgualar > 0 ? AccionApuesta.Igualar : AccionApuesta.Pasar, 0);
        if (hecho)
        {
            game.LastActivityAt = DateTimeOffset.UtcNow;
            _ = persistence.SaveAsync(game);
        }
        return hecho;
    }

    // ── Revelar y repartir el bote ──────────────────────────────────────────

    private List<HandResultDto> RevelarApuestasLocked(GameState game)
    {
        // El orden de juego de la ronda, antes de quitar a los que salieron: lo
        // que no se divide del bote va al primero de los ganadores en ese orden.
        var n = game.Players.Count;
        var orden = game.Players
            .Select((p, i) => (p.Id, Distancia: ((i - game.StartPlayerIndex) % n + n) % n))
            .ToDictionary(x => x.Id, x => x.Distancia);

        if (game.Players.RemoveAll(p => p.HasLeft) > 0)
            InheritCreatorLocked(game);

        var siguen = game.Players.Where(Participa).ToList();
        List<HandResultDto> results = [];
        List<PlayerState> ganadores;

        if (siguen.Count >= 2)
        {
            results = siguen
                .Select(p => scoringService.EvaluateHand(p.Id, p.Name, p.Hand))
                .OrderByDescending(r => r.HandRank)
                .ToList();
            foreach (var r in results)
                r.Rank = results.Count(o => o.HandRank > r.HandRank) + 1;

            var mejores = results.Where(r => r.Rank == 1).Select(r => r.PlayerId).ToHashSet();
            ganadores = siguen.Where(p => mejores.Contains(p.Id)).OrderBy(p => orden[p.Id]).ToList();
        }
        else
        {
            // Todos los demas se retiraron (o salieron): cobra sin ensenar.
            ganadores = siguen;
            game.GanoSinEnsenar = siguen.Count == 1;
        }

        var reparto = ReglasApuestas.Repartir(game.Bote, ganadores.Count);
        for (var i = 0; i < ganadores.Count; i++)
        {
            ganadores[i].Fichas += reparto[i];
            ganadores[i].GanadoRonda = reparto[i];
            ganadores[i].Wins++;
        }
        // Sin nadie que cobre (salieron todos a la vez) el bote se pierde.
        game.Bote = 0;

        EliminarSinAnteLocked(game);

        foreach (var p in game.Players.Where(p => p.IsBot || p.Eliminado))
            p.WantsToContinue = true;

        game.LastResults = results;
        game.Status = GameStatus.Finished;
        game.LastActivityAt = DateTimeOffset.UtcNow;
        game.ContinueDeadline = DateTimeOffset.UtcNow + ContinueTimeout;

        ComprobarFinApuestasLocked(game);

        logger.LogInformation("Game {GameId} round {Round} finished. Pot to: '{Winners}'{Hidden}",
            game.Id, game.RoundNumber, string.Join("', '", ganadores.Select(g => g.Name)),
            game.GanoSinEnsenar ? " (sin ensenar)" : "");

        _ = persistence.SaveAsync(game);
        return results;
    }

    // Quien no puede pagar el ante de la ronda siguiente queda eliminado. Su
    // puesto: detras de todos los que siguen; entre los que caen en la misma
    // ronda, delante quien la empezo con mas fichas, y a igualdad comparten.
    private static void EliminarSinAnteLocked(GameState game)
    {
        var anteSiguiente = ReglasApuestas.Ante(game.RoundNumber + 1);
        var caen = game.Players.Where(p => !p.Eliminado && p.Fichas < anteSiguiente).ToList();
        if (caen.Count == 0) return;

        var quedan = game.Players.Count(p => !p.Eliminado) - caen.Count;
        foreach (var p in caen)
            p.Puesto = quedan + 1 + caen.Count(o => o.FichasInicio > p.FichasInicio);
        foreach (var p in caen)
            p.Eliminado = true;
    }

    // La partida acaba cuando queda uno con fichas, o ninguno de los que
    // siguen es humano (los bots no juegan solos). Los que quedan se ordenan
    // por fichas.
    private void ComprobarFinApuestasLocked(GameState game)
    {
        if (!game.FichasRepartidas || game.GameOver) return;

        var vivos = game.Players.Where(p => !p.Eliminado).ToList();
        if (vivos.Count >= 2 && vivos.Any(p => !p.IsBot)) return;

        foreach (var p in vivos)
            p.Puesto = vivos.Count(o => o.Fichas > p.Fichas) + 1;
        game.GameOver = true;
        logger.LogInformation("Game {GameId} over — betting mode, winner(s): '{Winners}'",
            game.Id, string.Join("', '", vivos.Where(p => p.Puesto == 1).Select(p => p.Name)));
    }
}
