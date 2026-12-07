using Triker.Shared.Models;

namespace Triker.Shared.Dtos;

public class CreateGameRequest
{
    public string PlayerName { get; set; } = "";
    public string GameName { get; set; } = "";
    public int TargetWins { get; set; } = 0;
    public bool IsPrivate { get; set; } = false;
    // Bots con los que empezar ya ("Jugar ahora"): con alguno la partida no
    // pasa por la sala de espera. La API lo ajusta a lo que cabe en la mesa.
    public int Bots { get; set; } = 0;
    public ModoJuego Modo { get; set; } = ModoJuego.Estandar;
}

// Una accion en una ronda de apuestas. Cantidad solo cuenta al subir: lo que
// se pone por encima de la apuesta mayor de la mesa, ademas de igualarla.
public class ApuestaRequest
{
    public AccionApuesta Accion { get; set; }
    public int Cantidad { get; set; }
}

public class JoinGameRequest
{
    public string PlayerName { get; set; } = "";
    public string? AccessCode { get; set; }
}

public class DiscardRequest
{
    public List<Guid> CardIds { get; set; } = [];
}

public class ContinueRequest
{
    public bool WantsToContinue { get; set; }
}

public class JoinResponse
{
    public Guid PlayerId { get; set; }
    // Secreto del asiento: solo lo recibe quien crea o se une (ver ApiHeaders).
    public string PlayerToken { get; set; } = "";
    public GameStateDto GameState { get; set; } = null!;
}
