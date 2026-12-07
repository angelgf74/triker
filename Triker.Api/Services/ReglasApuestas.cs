namespace Triker.Api.Services;

// Cifras y cuentas del modo Apuestas, sin estado: lo que GameService aplica y
// los tests comprueban a partir de las reglas.
//
//   - Cada jugador empieza con FichasIniciales y antes de repartir pone el
//     ante en el bote. El ante (y con el la subida minima) se dobla cada
//     RondasPorNivel rondas, para que la partida acabe.
//   - Ronda: apuesta, descarte, apuesta. En cada ronda de apuestas hay una
//     vuelta en la que cada uno pasa, sube o se retira, y despues una vuelta
//     corta en la que quien no ha igualado lo mas alto solo puede igualar o
//     retirarse.
//   - Nadie puede llevar la apuesta mas alla de las fichas del que menos tiene
//     entre los que siguen: todos pueden igualar siempre y no hay botes
//     secundarios.
//   - Quien no puede pagar el ante de la ronda siguiente queda eliminado.
//   - El bote se reparte a partes iguales entre los que empatan con la mejor
//     jugada; lo que no se divide va al primero de ellos en el orden de juego.
public static class ReglasApuestas
{
    public const int FichasIniciales = 100;
    public const int AnteBase = 2;
    public const int RondasPorNivel = 5;

    // Nivel 0 en las rondas 1-5, 1 en las 6-10... El tope de nivel solo evita
    // que el desplazamiento se desborde en una partida eterna.
    public static int Nivel(int ronda) => Math.Min(20, Math.Max(0, ronda - 1) / RondasPorNivel);

    public static int Ante(int ronda) => AnteBase << Nivel(ronda);

    public static int SubidaMinima(int ronda) => Ante(ronda);

    // Contando la actual: en la ronda 1 quedan 5, en la 5 queda 1.
    public static int RondasParaSubir(int ronda) => RondasPorNivel - Math.Max(0, ronda - 1) % RondasPorNivel;

    // Reparte el bote entre los ganadores, que llegan ya en el orden de juego
    // (el primero es el mas cercano a quien abrio la ronda). Devuelve lo que se
    // lleva cada uno, en ese mismo orden.
    public static int[] Repartir(int bote, int ganadores)
    {
        if (ganadores <= 0) return [];
        var parte = bote / ganadores;
        var reparto = Enumerable.Repeat(parte, ganadores).ToArray();
        reparto[0] += bote - parte * ganadores;
        return reparto;
    }
}
