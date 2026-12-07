using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Triker.Api.Data;
using Triker.Api.Services;
using Triker.Api.State;
using Triker.Shared.Models;

namespace Triker.Tests;

// El modo Apuestas, a partir de las reglas acordadas:
//   - 100 fichas; antes de repartir cada uno pone el ante (2, doblado cada 5 rondas).
//   - Ronda: apuesta, descarte, apuesta. En cada apuesta una vuelta en la que
//     cada uno pasa, sube o se retira, y una vuelta corta para igualar o
//     retirarse quien no haya igualado.
//   - Subida minima: el ante. Tope: las fichas del que menos tiene de los que siguen.
//   - Gana la mejor jugada; empate: a partes iguales, el resto al primero en el
//     orden de juego.
//   - Si todos menos uno se retiran, cobra sin ensenar y la ronda acaba.
//   - Quien no llega al ante siguiente queda eliminado; la partida acaba con un
//     solo jugador con fichas o sin humanos con fichas.
//   - Tiempo agotado en una apuesta: iguala (o pasa si no debe nada).
public class ApuestasTests
{
    private sealed class SinBase : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => throw new InvalidOperationException("sin base en las pruebas");
    }

    private static GameService Nuevo()
    {
        var scoring = new ScoringService();
        return new GameService(new DeckService(), scoring, new BotService(scoring),
            new GamePersistenceService(new SinBase(), NullLogger<GamePersistenceService>.Instance),
            NullLogger<GameService>.Instance);
    }

    // Ana, Berto y Carla (en ese orden de juego en la primera ronda), ya repartida.
    private static (GameService svc, GameState game, PlayerState ana, PlayerState berto, PlayerState carla) Mesa()
    {
        var svc = Nuevo();
        var (game, ana) = svc.CreateGame("mesa", "Ana", modo: ModoJuego.Apuestas)!.Value;
        var (_, _, berto) = svc.JoinGame(game.Id, "Berto");
        var (_, _, carla) = svc.JoinGame(game.Id, "Carla");
        Assert.True(svc.StartGame(game.Id, ana.Id));
        return (svc, game, ana, berto!, carla!);
    }

    private static Card C(Letter l, Figure f, CardColor c) => new(Guid.NewGuid(), l, f, c);

    // Ninguna carta comparte nada con otra.
    private static List<Card> SinJugada() =>
    [
        C(Letter.T, Figure.Circle, CardColor.Red), C(Letter.R, Figure.Square, CardColor.Green),
        C(Letter.I, Figure.Star, CardColor.Blue), C(Letter.A, Figure.Clover, CardColor.Black),
        C(Letter.G, Figure.Diamond, CardColor.Orange),
    ];

    // Dos cartas comparten solo la letra.
    private static List<Card> Pareja() =>
    [
        C(Letter.T, Figure.Circle, CardColor.Red), C(Letter.T, Figure.Square, CardColor.Green),
        C(Letter.I, Figure.Star, CardColor.Blue), C(Letter.A, Figure.Clover, CardColor.Black),
        C(Letter.G, Figure.Diamond, CardColor.Orange),
    ];

    private static void Actua(GameService svc, GameState game, AccionApuesta accion, int cantidad = 0)
        => Assert.True(svc.Apostar(game.Id, game.CurrentTurnPlayer!.Id, accion, cantidad),
            $"{game.CurrentTurnPlayer!.Name} no pudo {accion} {cantidad}");

    private static void PasanTodos(GameService svc, GameState game)
    {
        var fase = game.Fase;
        while (game.Status == GameStatus.Playing && game.Fase == fase)
            Actua(svc, game, AccionApuesta.Pasar);
    }

    private static void DescartanNada(GameService svc, GameState game)
    {
        while (game.Status == GameStatus.Playing && game.Fase == FaseRonda.Descarte)
            Assert.True(svc.SubmitDiscard(game.Id, game.CurrentTurnPlayer!.Id, []));
    }

    // ── Cifras ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, 2)]
    [InlineData(5, 2)]
    [InlineData(6, 4)]
    [InlineData(10, 4)]
    [InlineData(11, 8)]
    [InlineData(16, 16)]
    public void El_ante_es_2_y_se_dobla_cada_5_rondas(int ronda, int ante)
    {
        Assert.Equal(ante, ReglasApuestas.Ante(ronda));
        Assert.Equal(ante, ReglasApuestas.SubidaMinima(ronda));
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(5, 1)]
    [InlineData(6, 5)]
    public void Se_cuentan_las_rondas_que_faltan_para_subir_el_ante(int ronda, int faltan)
        => Assert.Equal(faltan, ReglasApuestas.RondasParaSubir(ronda));

    [Fact]
    public void El_bote_se_reparte_a_partes_iguales_y_el_resto_va_al_primero()
    {
        Assert.Equal([4, 3, 3], ReglasApuestas.Repartir(10, 3));
        Assert.Equal([5, 5], ReglasApuestas.Repartir(10, 2));
        Assert.Equal([7], ReglasApuestas.Repartir(7, 1));
    }

    // ── Crear y repartir ────────────────────────────────────────────────────

    [Fact]
    public void Al_repartir_cada_uno_pone_el_ante_de_sus_100_fichas()
    {
        var (_, game, ana, berto, carla) = Mesa();

        Assert.Equal(ModoJuego.Apuestas, game.Modo);
        Assert.Equal(0, game.TargetWins);
        Assert.All([ana, berto, carla], p => Assert.Equal(98, p.Fichas));
        Assert.Equal(6, game.Bote);
        Assert.Equal(FaseRonda.PrimeraApuesta, game.Fase);
        Assert.Equal(ana.Id, game.CurrentTurnPlayer!.Id);
    }

    [Fact]
    public void Con_apuestas_no_hay_meta_de_victorias()
    {
        var svc = Nuevo();
        var (game, _) = svc.CreateGame("mesa", "Ana", targetWins: 5, modo: ModoJuego.Apuestas)!.Value;
        Assert.Equal(0, game.TargetWins);
    }

    [Fact]
    public void El_modo_estandar_sigue_sin_fichas_ni_fases()
    {
        var svc = Nuevo();
        var (game, ana) = svc.CreateGame("mesa", "Ana")!.Value;
        svc.JoinGame(game.Id, "Berto");
        Assert.True(svc.StartGame(game.Id, ana.Id));

        Assert.Equal(ModoJuego.Estandar, game.Modo);
        Assert.Equal(FaseRonda.Descarte, game.Fase);
        Assert.Equal(0, game.Bote);
        Assert.All(game.Players, p => Assert.Equal(0, p.Fichas));
        Assert.False(svc.Apostar(game.Id, ana.Id, AccionApuesta.Pasar, 0));
    }

    [Fact]
    public void Un_snapshot_sin_modo_se_carga_como_estandar()
    {
        var opciones = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var json = JsonSerializer.Serialize(new GameState(), opciones);
        var sinModo = System.Text.RegularExpressions.Regex.Replace(json, "\"Modo\":\"[A-Za-z]+\",?", "");
        Assert.DoesNotContain("\"Modo\"", sinModo);

        var game = JsonSerializer.Deserialize<GameState>(sinModo, opciones)!;
        Assert.Equal(ModoJuego.Estandar, game.Modo);
    }

    // ── Validacion de cada accion ───────────────────────────────────────────

    [Fact]
    public void Solo_actua_quien_tiene_el_turno()
    {
        var (svc, game, _, berto, _) = Mesa();
        Assert.False(svc.Apostar(game.Id, berto.Id, AccionApuesta.Pasar, 0));
        Assert.False(svc.Apostar(game.Id, Guid.NewGuid(), AccionApuesta.Pasar, 0));
    }

    [Fact]
    public void No_se_descarta_durante_una_ronda_de_apuestas()
    {
        var (svc, game, ana, _, _) = Mesa();
        Assert.False(svc.SubmitDiscard(game.Id, ana.Id, []));
    }

    [Fact]
    public void Pasar_solo_sin_deuda_e_igualar_solo_con_ella()
    {
        var (svc, game, _, berto, _) = Mesa();
        Assert.False(svc.Apostar(game.Id, game.CurrentTurnPlayer!.Id, AccionApuesta.Igualar, 0));
        Actua(svc, game, AccionApuesta.Subir, 2);

        Assert.Equal(berto.Id, game.CurrentTurnPlayer!.Id);
        Assert.False(svc.Apostar(game.Id, berto.Id, AccionApuesta.Pasar, 0));
        Actua(svc, game, AccionApuesta.Igualar);
        Assert.Equal(96, berto.Fichas);
    }

    [Fact]
    public void La_subida_va_del_ante_al_monton_mas_pequeno_de_los_que_siguen()
    {
        var (svc, game, ana, berto, _) = Mesa();
        berto.Fichas = 10;   // el que menos tiene de los que siguen

        Assert.False(svc.Apostar(game.Id, ana.Id, AccionApuesta.Subir, 1));    // menos que el ante
        Assert.False(svc.Apostar(game.Id, ana.Id, AccionApuesta.Subir, 11));   // mas de lo que Berto puede igualar
        Assert.False(svc.Apostar(game.Id, ana.Id, AccionApuesta.Subir, -5));
        Actua(svc, game, AccionApuesta.Subir, 10);

        Assert.Equal(88, ana.Fichas);
        Assert.Equal(16, game.Bote);
    }

    [Fact]
    public void Quien_se_retira_deja_de_limitar_el_tope()
    {
        var (svc, game, _, berto, carla) = Mesa();
        berto.Fichas = 4;
        Actua(svc, game, AccionApuesta.Pasar);       // Ana
        Actua(svc, game, AccionApuesta.Retirarse);   // Berto
        // Con Berto dentro, el tope seria 4.
        Assert.True(svc.Apostar(game.Id, carla.Id, AccionApuesta.Subir, 50));
    }

    // ── Vueltas y fases ─────────────────────────────────────────────────────

    [Fact]
    public void Una_ronda_es_apuesta_descarte_apuesta_y_revelar()
    {
        var (svc, game, _, _, _) = Mesa();

        PasanTodos(svc, game);
        Assert.Equal(FaseRonda.Descarte, game.Fase);
        DescartanNada(svc, game);
        Assert.Equal(FaseRonda.SegundaApuesta, game.Fase);
        PasanTodos(svc, game);
        Assert.Equal(GameStatus.Revealing, game.Status);
    }

    [Fact]
    public void Tras_una_subida_quien_ya_hablo_solo_puede_igualar_o_retirarse()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Pasar);        // Ana
        Actua(svc, game, AccionApuesta.Subir, 4);     // Berto
        Actua(svc, game, AccionApuesta.Igualar);      // Carla

        // Vuelta corta: le toca a Ana, que paso antes de la subida.
        Assert.Equal(FaseRonda.PrimeraApuesta, game.Fase);
        Assert.Equal(ana.Id, game.CurrentTurnPlayer!.Id);
        Assert.False(svc.Apostar(game.Id, ana.Id, AccionApuesta.Subir, 2));
        Assert.False(svc.Apostar(game.Id, ana.Id, AccionApuesta.Pasar, 0));
        Actua(svc, game, AccionApuesta.Igualar);

        // Ya han igualado todos: Berto y Carla no vuelven a hablar.
        Assert.Equal(FaseRonda.Descarte, game.Fase);
        Assert.All([ana, berto, carla], p => Assert.Equal(94, p.Fichas));
        Assert.Equal(18, game.Bote);
    }

    [Fact]
    public void En_la_primera_vuelta_cada_uno_puede_subir_sobre_la_subida_anterior()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Subir, 2);     // Ana: 2
        Actua(svc, game, AccionApuesta.Subir, 4);     // Berto: 6
        Actua(svc, game, AccionApuesta.Igualar);      // Carla: 6

        Assert.Equal(ana.Id, game.CurrentTurnPlayer!.Id);   // vuelta corta, debe 4
        Actua(svc, game, AccionApuesta.Igualar);
        Assert.Equal(FaseRonda.Descarte, game.Fase);
        Assert.All([ana, berto, carla], p => Assert.Equal(92, p.Fichas));
    }

    [Fact]
    public void Quien_se_retira_no_descarta_ni_vuelve_a_hablar()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Pasar);        // Ana
        Actua(svc, game, AccionApuesta.Retirarse);    // Berto
        Actua(svc, game, AccionApuesta.Pasar);        // Carla

        Assert.Equal(FaseRonda.Descarte, game.Fase);
        Assert.True(svc.SubmitDiscard(game.Id, ana.Id, []));
        Assert.Equal(carla.Id, game.CurrentTurnPlayer!.Id);
        Assert.True(berto.Retirado);
    }

    // ── El bote ─────────────────────────────────────────────────────────────

    [Fact]
    public void La_mejor_jugada_se_lleva_todo_el_bote()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Subir, 4);
        Actua(svc, game, AccionApuesta.Igualar);
        Actua(svc, game, AccionApuesta.Igualar);
        DescartanNada(svc, game);
        PasanTodos(svc, game);

        ana.Hand = SinJugada(); berto.Hand = Pareja(); carla.Hand = SinJugada();
        var results = svc.GetRevealedHands(game.Id)!;

        Assert.Equal(3, results.Count);
        Assert.Equal(94 + 18, berto.Fichas);
        Assert.Equal(18, berto.GanadoRonda);
        Assert.Equal(94, ana.Fichas);
        Assert.Equal(94, carla.Fichas);
        Assert.Equal(0, game.Bote);
        Assert.Equal(GameStatus.Finished, game.Status);
    }

    [Fact]
    public void Con_empate_el_bote_se_parte_y_lo_que_sobra_va_al_primero_en_el_orden_de_juego()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        PasanTodos(svc, game);
        DescartanNada(svc, game);
        PasanTodos(svc, game);
        game.Bote = 7;   // impar, para que sobre una ficha al partirlo entre dos

        ana.Hand = SinJugada(); berto.Hand = Pareja(); carla.Hand = Pareja();
        svc.GetRevealedHands(game.Id);

        // Orden de juego desde Ana (abre la ronda): Berto va antes que Carla.
        Assert.Equal(98 + 4, berto.Fichas);
        Assert.Equal(98 + 3, carla.Fichas);
        Assert.Equal(98, ana.Fichas);
    }

    [Fact]
    public void Si_todos_menos_uno_se_retiran_cobra_sin_ensenar_y_la_ronda_acaba()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Subir, 10);    // Ana
        Actua(svc, game, AccionApuesta.Retirarse);    // Berto
        Actua(svc, game, AccionApuesta.Retirarse);    // Carla

        Assert.Equal(GameStatus.Revealing, game.Status);
        var results = svc.GetRevealedHands(game.Id)!;

        Assert.Empty(results);
        Assert.True(game.GanoSinEnsenar);
        Assert.Equal(98 - 10 + 16, ana.Fichas);

        // Nadie ve la mano de nadie: ni la del ganador ni la de los retirados.
        var deBerto = svc.ToDto(game, berto.Id);
        Assert.Empty(deBerto.Players.Single(p => p.Id == ana.Id).Hand);
        Assert.Empty(deBerto.Players.Single(p => p.Id == carla.Id).Hand);
        Assert.NotEmpty(deBerto.Players.Single(p => p.Id == berto.Id).Hand);
    }

    [Fact]
    public void Al_ensenar_no_se_ven_las_manos_de_los_que_se_retiraron()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Pasar);
        Actua(svc, game, AccionApuesta.Retirarse);    // Berto
        Actua(svc, game, AccionApuesta.Pasar);
        DescartanNada(svc, game);
        PasanTodos(svc, game);
        var results = svc.GetRevealedHands(game.Id)!;

        Assert.Equal(2, results.Count);
        Assert.DoesNotContain(results, r => r.PlayerId == berto.Id);
        var deAna = svc.ToDto(game, ana.Id);
        Assert.Empty(deAna.Players.Single(p => p.Id == berto.Id).Hand);
        Assert.NotEmpty(deAna.Players.Single(p => p.Id == carla.Id).Hand);
    }

    [Fact]
    public void Mientras_se_juega_nadie_ve_manos_ajenas()
    {
        var (svc, game, ana, berto, _) = Mesa();
        var dto = svc.ToDto(game, ana.Id);
        Assert.NotEmpty(dto.Players.Single(p => p.Id == ana.Id).Hand);
        Assert.Empty(dto.Players.Single(p => p.Id == berto.Id).Hand);
    }

    // ── Tiempo agotado y salir de la mesa ───────────────────────────────────

    [Fact]
    public void Con_el_tiempo_agotado_en_una_apuesta_el_jugador_iguala_o_pasa()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Assert.True(svc.PassOnTimeout(game.Id, ana.Id).Passed);
        Assert.Equal(AccionApuesta.Pasar, ana.UltimaAccion);

        Actua(svc, game, AccionApuesta.Subir, 6);     // Berto
        Assert.True(svc.PassOnTimeout(game.Id, carla.Id).Passed);
        Assert.Equal(AccionApuesta.Igualar, carla.UltimaAccion);
        Assert.False(carla.Retirado);
        Assert.Equal(98 - 6, carla.Fichas);
        Assert.True(carla.TurnTimedOut);
    }

    [Fact]
    public void Salir_a_mitad_de_ronda_cuenta_como_retirarse_y_lo_puesto_queda_en_el_bote()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Subir, 8);     // Ana
        Actua(svc, game, AccionApuesta.Igualar);      // Berto
        Assert.True(svc.LeaveGame(game.Id, berto.Id));
        Actua(svc, game, AccionApuesta.Retirarse);    // Carla

        // Solo queda Ana: cobra todo, lo de Berto incluido.
        Assert.Equal(GameStatus.Revealing, game.Status);
        svc.GetRevealedHands(game.Id);
        Assert.Equal(98 - 8 + 6 + 16, ana.Fichas);
        Assert.DoesNotContain(game.Players, p => p.Id == berto.Id);
    }

    [Fact]
    public void Si_sale_quien_tiene_el_turno_pasa_al_siguiente()
    {
        var (svc, game, ana, berto, _) = Mesa();
        Assert.True(svc.LeaveGame(game.Id, ana.Id));
        Assert.Equal(berto.Id, game.CurrentTurnPlayer!.Id);
        Assert.Equal(FaseRonda.PrimeraApuesta, game.Fase);
    }

    // ── Eliminacion y fin de partida ────────────────────────────────────────

    [Fact]
    public void Quien_no_llega_al_ante_siguiente_queda_eliminado_y_no_vuelve_a_jugar()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Subir, 97);    // Ana lo pone todo menos 1
        Actua(svc, game, AccionApuesta.Igualar);      // Berto
        Actua(svc, game, AccionApuesta.Retirarse);    // Carla
        DescartanNada(svc, game);
        PasanTodos(svc, game);
        ana.Hand = SinJugada(); berto.Hand = Pareja();
        svc.GetRevealedHands(game.Id);

        Assert.True(ana.Eliminado);
        Assert.Equal(3, ana.Puesto);
        Assert.False(game.GameOver);
        Assert.True(ana.WantsToContinue);   // no hace esperar a la mesa

        Assert.True(svc.SetContinue(game.Id, berto.Id, true));
        Assert.True(svc.SetContinue(game.Id, carla.Id, true));
        Assert.Equal(GameStatus.Playing, game.Status);
        Assert.Empty(ana.Hand);
        Assert.Equal(1, ana.Fichas);
        Assert.NotEqual(ana.Id, game.CurrentTurnPlayer!.Id);

        // La ronda sigue sin ella: dos jugadores, bote de dos antes.
        Assert.Equal(4, game.Bote);
    }

    [Fact]
    public void Los_que_caen_en_la_misma_ronda_se_ordenan_por_las_fichas_con_que_la_empezaron()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        ana.Fichas = 50; ana.FichasInicio = 52;        // tras el ante
        berto.Fichas = 30; berto.FichasInicio = 32;
        Actua(svc, game, AccionApuesta.Subir, 30);    // Ana (tope: 30 de Berto)
        Actua(svc, game, AccionApuesta.Igualar);      // Berto
        Actua(svc, game, AccionApuesta.Igualar);      // Carla
        DescartanNada(svc, game);
        ana.Fichas = 1;                               // se queda sin ante
        PasanTodos(svc, game);
        ana.Hand = SinJugada(); berto.Hand = SinJugada(); carla.Hand = Pareja();
        svc.GetRevealedHands(game.Id);

        Assert.True(ana.Eliminado);
        Assert.True(berto.Eliminado);
        Assert.Equal(2, ana.Puesto);                  // empezo con mas
        Assert.Equal(3, berto.Puesto);
        Assert.True(game.GameOver);
        Assert.Equal(1, carla.Puesto);
    }

    [Fact]
    public void La_partida_acaba_cuando_no_queda_ningun_humano_con_fichas()
    {
        var svc2 = Nuevo();
        var (g2, eva) = svc2.CreateGame("mesa", "Eva", bots: 2, modo: ModoJuego.Apuestas)!.Value;
        Assert.True(svc2.Apostar(g2.Id, eva.Id, AccionApuesta.Retirarse, 0));
        eva.Fichas = 1;   // sin ante para la ronda siguiente
        while (g2.Status == GameStatus.Playing)
            Assert.True(svc2.ProcessBotTurn(g2.Id));
        svc2.GetRevealedHands(g2.Id);

        Assert.True(eva.Eliminado);
        Assert.True(g2.GameOver);
        Assert.All(g2.Players.Where(p => p.IsBot), b => Assert.NotNull(b.Puesto));
    }

    [Fact]
    public void Si_entre_rondas_solo_queda_uno_con_fichas_la_partida_acaba()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Retirarse);
        Actua(svc, game, AccionApuesta.Retirarse);
        svc.GetRevealedHands(game.Id);   // gana Carla sin ensenar
        Assert.False(game.GameOver);

        Assert.True(svc.SetContinue(game.Id, ana.Id, false));
        Assert.False(game.GameOver);
        Assert.True(svc.SetContinue(game.Id, berto.Id, false));

        Assert.True(game.GameOver);
        Assert.Equal(1, carla.Puesto);
        Assert.Equal(GameStatus.Finished, game.Status);
    }

    [Fact]
    public void Tras_un_reinicio_un_eliminado_no_acorta_el_plazo_para_seguir()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Subir, 97);
        Actua(svc, game, AccionApuesta.Igualar);
        Actua(svc, game, AccionApuesta.Retirarse);
        DescartanNada(svc, game);
        PasanTodos(svc, game);
        ana.Hand = SinJugada(); berto.Hand = Pareja();
        svc.GetRevealedHands(game.Id);
        Assert.True(ana.Eliminado);
        Assert.False(berto.WantsToContinue);
        Assert.False(carla.WantsToContinue);

        var ahora = DateTimeOffset.UtcNow;
        Nuevo().RestoreGames([game], ahora);

        // Nadie que juegue ha decidido: el plazo largo, no el minuto.
        Assert.Equal(ahora + GameService.ContinueTimeout, game.ContinueDeadline);
    }

    [Fact]
    public void Solo_se_entra_en_la_sala_de_espera()
    {
        var (svc, game, _, _, _) = Mesa();
        var (resultado, _, _) = svc.JoinGame(game.Id, "Tarde");
        Assert.Equal(GameService.JoinResult.NotWaiting, resultado);
    }

    // ── Restaurar tras un reinicio ──────────────────────────────────────────

    [Fact]
    public void Una_ronda_de_apuestas_se_restaura_donde_estaba()
    {
        var (svc, game, ana, berto, carla) = Mesa();
        Actua(svc, game, AccionApuesta.Pasar);
        Actua(svc, game, AccionApuesta.Subir, 4);

        var opciones = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var copia = JsonSerializer.Deserialize<GameState>(JsonSerializer.Serialize(game, opciones), opciones)!;
        var nuevo = Nuevo();
        var (restauradas, _) = nuevo.RestoreGames([copia], DateTimeOffset.UtcNow);
        Assert.Single(restauradas);

        Assert.Equal(ModoJuego.Apuestas, copia.Modo);
        Assert.Equal(FaseRonda.PrimeraApuesta, copia.Fase);
        Assert.Equal(10, copia.Bote);
        Assert.Equal(carla.Id, copia.CurrentTurnPlayer!.Id);
        Assert.True(nuevo.Apostar(copia.Id, carla.Id, AccionApuesta.Igualar, 0));
        Assert.Equal(ana.Id, copia.CurrentTurnPlayer!.Id);   // vuelta corta
        Assert.Equal(berto.Id, copia.Players[1].Id);
    }
}
