using System.Collections.Concurrent;
using Triker.Api.State;
using Triker.Shared.Models;

namespace Triker.Api.Services;

public class BotService(ScoringService scoringService)
{
    // 12 por personalidad. La mesa admite 16 jugadores (MaxPlayers en
    // GameRoom.razor), asi que llenarla entera de bots deja 20 nombres sin usar
    // y las partidas no salen siempre con el mismo reparto. Con 12 en total se
    // agotaba la lista en cada mesa llena y aparecian los "Bot-799" de reserva.
    // Nombres cortos a proposito: cada rival es una fila de una linea.
    private static readonly (string Name, BotPersonality Personality)[] Roster =
    [
        ("Atlas",  BotPersonality.Conservative),
        ("Vega",   BotPersonality.Conservative),
        ("Lyra",   BotPersonality.Conservative),
        ("Nyx",    BotPersonality.Conservative),
        ("Ceres",  BotPersonality.Conservative),
        ("Juno",   BotPersonality.Conservative),
        ("Vesta",  BotPersonality.Conservative),
        ("Selene", BotPersonality.Conservative),
        ("Titan",  BotPersonality.Conservative),
        ("Rhea",   BotPersonality.Conservative),
        ("Iris",   BotPersonality.Conservative),
        ("Pallas", BotPersonality.Conservative),

        ("Echo",   BotPersonality.Balanced),
        ("Zara",   BotPersonality.Balanced),
        ("Pixel",  BotPersonality.Balanced),
        ("Orion",  BotPersonality.Balanced),
        ("Astra",  BotPersonality.Balanced),
        ("Lumen",  BotPersonality.Balanced),
        ("Indigo", BotPersonality.Balanced),
        ("Delta",  BotPersonality.Balanced),
        ("Onyx",   BotPersonality.Balanced),
        ("Sigma",  BotPersonality.Balanced),
        ("Kira",   BotPersonality.Balanced),
        ("Quasar", BotPersonality.Balanced),

        ("Blaze",  BotPersonality.Aggressive),
        ("Rex",    BotPersonality.Aggressive),
        ("Nova",   BotPersonality.Aggressive),
        ("Kronos", BotPersonality.Aggressive),
        ("Ember",  BotPersonality.Aggressive),
        ("Vulcan", BotPersonality.Aggressive),
        ("Ares",   BotPersonality.Aggressive),
        ("Ignis",  BotPersonality.Aggressive),
        ("Talon",  BotPersonality.Aggressive),
        ("Draco",  BotPersonality.Aggressive),
        ("Furia",  BotPersonality.Aggressive),
        ("Sable",  BotPersonality.Aggressive),
    ];

    public (string Name, BotPersonality Personality) PickBot(IEnumerable<string> usedNames)
    {
        var taken = usedNames.ToHashSet();
        var available = Roster.Where(b => !taken.Contains(b.Name)).ToList();
        if (available.Count > 0)
            return available[Random.Shared.Next(available.Count)];
        var n = Random.Shared.Next(100, 999);
        return ($"Bot-{n}", (BotPersonality)Random.Shared.Next(3));
    }

    // Kept for backwards compatibility; personality defaults to Balanced.
    public string PickName(IEnumerable<string> usedNames) => PickBot(usedNames).Name;

    public List<Guid> ChooseDiscards(List<Card> hand, BotPersonality personality) => personality switch
    {
        BotPersonality.Conservative  => ChooseConservative(hand),
        BotPersonality.Aggressive    => ChooseAggressive(hand),
        _                            => ChooseBalanced(hand),
    };

    // ── Strategies ────────────────────────────────────────────────────────────

    // Keep all group cards, discard the rest (original behavior).
    private List<Guid> ChooseBalanced(List<Card> hand)
    {
        var result = scoringService.EvaluateHand(Guid.Empty, "", hand);
        var keep = result.Groups.SelectMany(g => g.Cards.Select(c => c.Id)).ToHashSet();
        return Discards(hand, keep);
    }

    // Pass if already holding a decent hand; otherwise improve but discard at most 2 cards.
    private List<Guid> ChooseConservative(List<Card> hand)
    {
        var result = scoringService.EvaluateHand(Guid.Empty, "", hand);
        if (result.HandRank >= HandRank.ParejaFuerte) return [];
        var keep = result.Groups.SelectMany(g => g.Cards.Select(c => c.Id)).ToHashSet();
        return Discards(hand, keep).Take(2).ToList();
    }

    // Keep only the single strongest group; if it's just a ParejaDebil, sometimes go all-in.
    private List<Guid> ChooseAggressive(List<Card> hand)
    {
        var result = scoringService.EvaluateHand(Guid.Empty, "", hand);

        // Already strong: don't risk it
        if (result.HandRank >= HandRank.TrikerDebil)
        {
            var keep = result.Groups.SelectMany(g => g.Cards.Select(c => c.Id)).ToHashSet();
            return Discards(hand, keep);
        }

        // Pick only the best single group
        var best = result.Groups
            .OrderByDescending(g => g.MatchingParams * 10 + g.Cards.Count)
            .FirstOrDefault();

        if (best == null)
        {
            // No groups: discard 3-4 cards
            return hand.OrderBy(_ => Random.Shared.Next()).Take(Random.Shared.Next(3, 5)).Select(c => c.Id).ToList();
        }

        // Weak single pair: 40% chance to discard all 5 and redraw completely
        if (best.MatchingParams == 1 && best.Cards.Count == 2 && Random.Shared.NextDouble() < 0.4)
            return hand.Select(c => c.Id).ToList();

        var keepIds = best.Cards.Select(c => c.Id).ToHashSet();
        return Discards(hand, keepIds);
    }

    private static List<Guid> Discards(List<Card> hand, HashSet<Guid> keepIds)
        => hand.Where(c => !keepIds.Contains(c.Id)).Select(c => c.Id).ToList();

    // ── Apuestas ──────────────────────────────────────────────────────────────
    // El bot solo ve lo que veria un jugador en su asiento: su mano y lo que es
    // publico en la mesa (bote, lo que hay que igualar, cuantos rivales siguen
    // y cuantas cartas descarto cada uno). Nada de manos ajenas.

    public readonly record struct SituacionApuesta(
        FaseRonda Fase,
        int PorIgualar,
        int Bote,
        bool PuedeSubir,
        int SubidaMinima,
        int SubidaMaxima,
        int Rivales,
        IReadOnlyList<int> DescartesRivales);

    private sealed record Perfil(double Subir, double Igualar, double Farol, double TamanoSubida);

    // Subir: equidad desde la que sube. Igualar: cuanto exige por encima de lo
    // que pide el bote (1 = justo lo que sale a cuenta). Farol: probabilidad de
    // subir sin mano. TamanoSubida: fraccion del bote.
    private static Perfil PerfilDe(BotPersonality p) => p switch
    {
        BotPersonality.Conservative => new(0.60, 1.0, 0.00, 0.25),
        BotPersonality.Aggressive   => new(0.45, 0.8, 0.15, 0.75),
        _                           => new(0.60, 1.0, 0.04, 0.50),
    };

    public (AccionApuesta Accion, int Cantidad) DecidirApuesta(
        List<Card> hand, BotPersonality personality, SituacionApuesta s, int n = 8, Random? azar = null)
    {
        azar ??= Random.Shared;
        var perfil = PerfilDe(personality);
        var rank = scoringService.EvaluateHand(Guid.Empty, "", hand).HandRank;
        var equidad = Equidad(rank, s, n);

        var subir = s.PuedeSubir && s.SubidaMaxima > 0
            && (equidad >= perfil.Subir || azar.NextDouble() < perfil.Farol);
        if (subir)
        {
            var cantidad = (int)Math.Round(s.Bote * perfil.TamanoSubida);
            return (AccionApuesta.Subir, Math.Clamp(cantidad, s.SubidaMinima, s.SubidaMaxima));
        }

        if (s.PorIgualar == 0) return (AccionApuesta.Pasar, 0);

        // Lo que tiene que ganar para que igualar salga a cuenta.
        var necesaria = (double)s.PorIgualar / (s.Bote + s.PorIgualar);
        return equidad >= necesaria * perfil.Igualar
            ? (AccionApuesta.Igualar, 0)
            : (AccionApuesta.Retirarse, 0);
    }

    // Probabilidad aproximada de llevarse el bote: la de que cada rival tenga
    // una jugada peor (la mitad de los empates cuentan a favor). Antes del
    // descarte se compara con lo que suele salir al repartir; despues, con lo
    // que suele quedar tras descartar. Un rival que no ha descartado nada
    // seguramente va servido: cuenta como uno de mano mejor de lo normal.
    private static double Equidad(HandRank rank, SituacionApuesta s, int n)
    {
        var tabla = s.Fase == FaseRonda.SegundaApuesta ? TablaTrasDescarte(n) : TablaReparto(n);
        var r = (int)rank;
        var contraUno = tabla.Peor[r] + tabla.Igual[r] / 2;
        var equidad = Math.Pow(contraUno, Math.Max(1, s.Rivales));
        foreach (var d in s.DescartesRivales)
            if (d == 0) equidad *= 0.8;
        return equidad;
    }

    // Frecuencia de cada jugada, medida una vez por tamano de baraja con el
    // mismo ScoringService: si cambian las reglas, cambian las tablas solas.
    private sealed record Tabla(double[] Peor, double[] Igual);

    private static readonly ConcurrentDictionary<int, Tabla> _reparto = new();
    private static readonly ConcurrentDictionary<int, Tabla> _trasDescarte = new();
    private const int ManosMuestra = 6000;

    private static Tabla TablaReparto(int n) => _reparto.GetOrAdd(n, k => Medir(k, descartar: false));
    private static Tabla TablaTrasDescarte(int n) => _trasDescarte.GetOrAdd(n, k => Medir(k, descartar: true));

    private static Tabla Medir(int n, bool descartar)
    {
        var scoring = new ScoringService();
        var bots = new BotService(scoring);
        var mazo = new DeckService().GenerateDeck(n).ToArray();
        var azar = new Random(1234 + n);
        var cuenta = new double[16];

        for (var i = 0; i < ManosMuestra; i++)
        {
            // Fisher-Yates parcial: solo hacen falta 10 cartas al azar.
            for (var k = 0; k < 10; k++)
            {
                var j = azar.Next(k, mazo.Length);
                (mazo[k], mazo[j]) = (mazo[j], mazo[k]);
            }
            var barajado = mazo.Take(10).ToList();
            var mano = barajado.Take(5).ToList();
            if (descartar)
            {
                var fuera = bots.ChooseBalanced(mano).ToHashSet();
                mano = [.. mano.Where(c => !fuera.Contains(c.Id)), .. barajado.Skip(5).Take(fuera.Count)];
            }
            cuenta[(int)scoring.EvaluateHand(Guid.Empty, "", mano).HandRank]++;
        }

        var igual = cuenta.Select(c => c / ManosMuestra).ToArray();
        var peor = new double[16];
        for (var r = 1; r < 16; r++) peor[r] = peor[r - 1] + igual[r - 1];
        return new Tabla(peor, igual);
    }
}
