using Boleta.Comum;

namespace Boleta.Painel;

// 6.4 · o robô que derruba todos: sem células, todos dividem as mesmas instâncias; com células, o robô só degrada a dele
public sealed partial class Painel
{
    /// <summary>O robô que dispara: robo-07 passa a mandar 400 ordens por segundo a mais (a carga normal é ~120/s, de todos).</summary>
    public const double EnxurradaDoRobo = 400;

    private void Robo(bool dispara)
    {
        if (dispara)
            _resultados["robo_antes"] = Celulas.Tipos.ToDictionary(t => t, t => (object)_m.JanelaDe(t, 5));
        _gerador.RoboExtra = dispara ? EnxurradaDoRobo : 0;
        Registrar(dispara ? $"o ROBÔ {Gerador.RoboQueDispara} DISPAROU: +{EnxurradaDoRobo:0} ordens/s" : "o robô parou");
    }
}
