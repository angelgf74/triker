using Triker.Shared.Models;

namespace Triker.Shared.Dtos;

public class GameStateDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public GameStatus Status { get; set; }
    public List<PlayerDto> Players { get; set; } = [];
    public int DeckSize { get; set; }
    public int CurrentTurnIndex { get; set; }
    public Guid CreatorId { get; set; }
    public int N { get; set; }
    public int RoundNumber { get; set; }
    public Guid? MyPlayerId { get; set; }
    public DateTimeOffset? TurnDeadline { get; set; }
    // Solo entre rondas: cuando salen de la mesa los que no hayan decidido.
    public DateTimeOffset? ContinueDeadline { get; set; }
    public int TargetWins { get; set; }
    public bool GameOver { get; set; }
    public bool IsPrivate { get; set; }
    public string? AccessCode { get; set; }
    public List<SpectatorDto> Spectators { get; set; } = [];
    public bool IAmSpectator { get; set; }

    // Resultados de la ronda, mientras la partida esta en Finished. Antes solo
    // llegaban en el evento HandsRevealed: quien recargaba o reconectaba en esa
    // pantalla se quedaba sin ellos y sin botones hasta que le echaba el
    // temporizador de 5 minutos.
    public List<HandResultDto>? Results { get; set; }

    // ── Modo Apuestas (en el Estandar quedan a cero) ──
    public ModoJuego Modo { get; set; }
    public FaseRonda Fase { get; set; }
    public int Bote { get; set; }
    public int Ante { get; set; }
    // Rondas que quedan, contando esta, hasta que se doblen el ante y la
    // subida minima.
    public int RondasParaSubirAnte { get; set; }
    // La apuesta mas alta de la fase entre quienes siguen en la ronda: es lo
    // que hay que igualar.
    public int ApuestaMayor { get; set; }
    // Hasta donde puede llegar la apuesta de la fase: las fichas del jugador
    // con menos entre los que siguen. Asi todos pueden igualar siempre.
    public int TopeApuesta { get; set; }
    public int SubidaMinima { get; set; }
    // En la primera vuelta de una ronda de apuestas se puede subir; en la
    // vuelta corta que la sigue, solo igualar o retirarse.
    public bool SePuedeSubir { get; set; }
    // La ronda la gano el unico que no se retiro, sin ensenar su mano.
    public bool GanoSinEnsenar { get; set; }
}
