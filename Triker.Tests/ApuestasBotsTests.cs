using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Triker.Api.Data;
using Triker.Api.Services;
using Triker.Api.State;
using Triker.Shared.Models;
using Xunit.Abstractions;

namespace Triker.Tests;

// Los bots en el modo Apuestas: que solo hagan jugadas validas, y que con las
// cifras elegidas (100 fichas, ante 2 doblado cada 5 rondas) las partidas
// acaben en un tiempo razonable y ninguna personalidad gane siempre.
public class ApuestasBotsTests(ITestOutputHelper salida)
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

    [Fact]
    public void La_decision_de_un_bot_siempre_es_una_jugada_permitida()
    {
        var bots = new BotService(new ScoringService());
        var mazo = new DeckService().GenerateDeck(8);
        var azar = new Random(7);

        for (var i = 0; i < 3000; i++)
        {
            var mano = mazo.OrderBy(_ => azar.Next()).Take(5).ToList();
            var porIgualar = azar.Next(3) == 0 ? 0 : azar.Next(1, 40);
            var maxima = azar.Next(0, 60);
            var minima = Math.Min(2, maxima);
            var puedeSubir = azar.Next(2) == 0;
            var s = new BotService.SituacionApuesta(
                azar.Next(2) == 0 ? FaseRonda.PrimeraApuesta : FaseRonda.SegundaApuesta,
                porIgualar, azar.Next(4, 300), puedeSubir, minima, maxima,
                azar.Next(1, 15), [.. Enumerable.Range(0, azar.Next(0, 4)).Select(_ => azar.Next(0, 6))]);

            var (accion, cantidad) = bots.DecidirApuesta(mano, (BotPersonality)azar.Next(3), s, 8, azar);

            switch (accion)
            {
                case AccionApuesta.Pasar: Assert.Equal(0, porIgualar); break;
                case AccionApuesta.Igualar: Assert.True(porIgualar > 0); break;
                case AccionApuesta.Subir:
                    Assert.True(puedeSubir && maxima > 0);
                    Assert.InRange(cantidad, minima, maxima);
                    break;
            }
        }
    }

    [Fact]
    public void Con_mano_de_las_mejores_ningun_bot_se_retira_ante_una_apuesta_pequena()
    {
        var bots = new BotService(new ScoringService());
        Card C(Letter l, Figure f, CardColor c) => new(Guid.NewGuid(), l, f, c);
        // Las cinco con la misma letra, figura y color... no existen dos iguales:
        // cinco con la misma letra y figura es de las jugadas mas altas.
        List<Card> mano =
        [
            C(Letter.T, Figure.Circle, CardColor.Red), C(Letter.T, Figure.Circle, CardColor.Green),
            C(Letter.T, Figure.Circle, CardColor.Blue), C(Letter.T, Figure.Circle, CardColor.Cyan),
            C(Letter.T, Figure.Circle, CardColor.Black),
        ];
        var s = new BotService.SituacionApuesta(FaseRonda.SegundaApuesta, 4, 20, false, 0, 0, 3, []);

        foreach (var p in Enum.GetValues<BotPersonality>())
            Assert.NotEqual(AccionApuesta.Retirarse, bots.DecidirApuesta(mano, p, s, 8, new Random(1)).Accion);
    }

    // Partidas enteras: un humano (que aqui juega con la logica del bot
    // equilibrado) y un bot de cada personalidad. La partida acaba cuando el
    // humano cae o queda uno solo.
    [Fact]
    public void Las_partidas_acaban_en_un_numero_razonable_de_rondas_y_nadie_gana_siempre()
    {
        const int partidas = 150;
        var rondas = new List<int>();
        var campeones = new Dictionary<string, int>();

        for (var i = 0; i < partidas; i++)
        {
            var svc = Nuevo();
            var (game, humano) = svc.CreateGame("sim", "Humano", modo: ModoJuego.Apuestas)!.Value;
            game.Players.AddRange(
            [
                new PlayerState { Name = "Conservador", IsBot = true, Personality = BotPersonality.Conservative },
                new PlayerState { Name = "Equilibrado", IsBot = true, Personality = BotPersonality.Balanced },
                new PlayerState { Name = "Agresivo",    IsBot = true, Personality = BotPersonality.Aggressive },
            ]);
            Assert.True(svc.StartGame(game.Id, humano.Id));

            while (!game.GameOver)
            {
                Assert.True(game.RoundNumber < 200, "una partida no deberia pasar de 200 rondas");
                while (game.Status == GameStatus.Playing)
                {
                    var turno = game.CurrentTurnPlayer!;
                    // El humano juega con la logica del bot el tiempo de su turno.
                    var esHumano = !turno.IsBot;
                    turno.IsBot = true;
                    Assert.True(svc.ProcessBotTurn(game.Id));
                    if (esHumano) turno.IsBot = false;
                }
                svc.GetRevealedHands(game.Id);
                if (!game.GameOver) Assert.True(svc.SetContinue(game.Id, humano.Id, true));
            }

            rondas.Add(game.RoundNumber);
            foreach (var c in game.Players.Where(p => p.Puesto == 1))
                campeones[c.Name] = campeones.GetValueOrDefault(c.Name) + 1;

            // Las fichas no se crean ni se pierden: siempre 400 en la mesa.
            Assert.Equal(400, game.Players.Sum(p => p.Fichas) + game.Bote);
        }

        rondas.Sort();
        salida.WriteLine($"Rondas por partida: mediana {rondas[rondas.Count / 2]}, " +
                         $"p10 {rondas[rondas.Count / 10]}, p90 {rondas[rondas.Count * 9 / 10]}, max {rondas[^1]}");
        foreach (var (nombre, n) in campeones.OrderByDescending(x => x.Value))
            salida.WriteLine($"  {nombre}: {n} partidas en primer puesto");

        // Ni partidas de un suspiro ni eternas.
        Assert.InRange(rondas[rondas.Count / 2], 4, 40);
        Assert.True(rondas[^1] <= 80, $"la mas larga duro {rondas[^1]} rondas");
        // Ninguna personalidad gana casi siempre.
        Assert.All(campeones.Values, n => Assert.True(n < partidas * 0.7, $"{n} de {partidas}"));
    }
}
