namespace Triker.Shared.Models;

public enum Letter { T, R, I, K, E, A, G, F }
public enum Figure { Circle, Square, Star, Triangle, Heart, Clover, Diamond, Spade }
public enum CardColor { Red, Green, Blue, Cyan, Magenta, Black, Orange, Brown }
public enum GameStatus { Waiting, Playing, Revealing, Finished }
public enum PlayerTurnStatus { Thinking, Ready }

// Estandar: se cuentan victorias (TargetWins). Apuestas: cada jugador empieza
// con fichas, las apuesta y queda eliminado al no poder pagar el ante.
public enum ModoJuego { Estandar, Apuestas }

// Fase de la ronda. En el modo Estandar siempre es Descarte; en Apuestas la
// ronda pasa por PrimeraApuesta, Descarte y SegundaApuesta.
public enum FaseRonda { Descarte, PrimeraApuesta, SegundaApuesta }

public enum AccionApuesta { Pasar, Igualar, Subir, Retirarse }

public enum HandRank
{
    SinJugada = 0,
    ParejaDebil = 1,
    DobleParejaDebil = 2,
    ParejaFuerte = 3,
    DobleParejaMedia = 4,
    DobleParejaFuerte = 5,
    TrioDebil = 6,
    FullDebil = 7,
    FullMixto2 = 8,
    TrioFuerte = 9,
    FullMixto1 = 10,
    TrikerDebil = 11,
    FullFuerte = 12,
    RetrikerDebil = 13,
    TrikerFuerte = 14,
    RetrikerFuerte = 15,
}
