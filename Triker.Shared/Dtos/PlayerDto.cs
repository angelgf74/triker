using Triker.Shared.Models;

namespace Triker.Shared.Dtos;

public class PlayerDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int HandSize { get; set; }
    public int DiscardCount { get; set; }
    public PlayerTurnStatus TurnStatus { get; set; }
    public bool IsCurrentTurn { get; set; }
    public bool WantsToContinue { get; set; }
    public bool IsBot { get; set; }
    public int Wins { get; set; }
    public int Seconds { get; set; }
    public int Thirds { get; set; }
    // El turno se paso solo al agotarse el tiempo, no lo decidio el jugador.
    public bool TurnTimedOut { get; set; }
    // Salio de la mesa a mitad de ronda: ya no juega y al revelar desaparece.
    public bool HasLeft { get; set; }
    public List<CardDto> Hand { get; set; } = [];

    // Jugada evaluada de la mano. El servidor solo la rellena para el propio
    // jugador durante la partida (para mostrar su mejor jugada en curso).
    public HandResultDto? Play { get; set; }

    // ── Modo Apuestas ──
    public int Fichas { get; set; }
    // Lo apostado en la fase actual y lo puesto en el bote en toda la ronda
    // (ante incluido).
    public int ApuestaFase { get; set; }
    public int Aportado { get; set; }
    public bool Retirado { get; set; }
    public bool Eliminado { get; set; }
    // Lo ultimo que hizo en la ronda de apuestas en curso; null si aun no ha
    // hablado en ella.
    public AccionApuesta? UltimaAccion { get; set; }
    // Fichas que se llevo del bote en la ultima ronda revelada.
    public int GanadoRonda { get; set; }
    // Puesto final: al quedar eliminado o al acabar la partida.
    public int? Puesto { get; set; }
}
