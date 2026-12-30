using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TPWiimote;

/// <summary>
/// Hay juegos que tardan mucho en abrir su ventana (Point Blank X: unos veinte segundos). Para entonces
/// Windows ya no deja que una ventana nueva se ponga delante de la que se está usando, que es la de
/// TeknoParrot, y el juego, que quiere la pantalla completa, se queda minimizado en la barra de tareas:
/// no se ve nada, no suena y TeknoParrot no le pasa ni la mira ni los botones.
/// Esto lo trae al frente una vez por partida, y solo si lo que hay delante es el propio TeknoParrot:
/// a otro programa no se le quita el sitio. TeknoParrot sí puede hacerlo, porque es quien está delante.
/// El juego se busca por el proceso que TeknoParrot ha lanzado (vale también para los que arrancan con
/// un cargador, como BudgieLoader) y, si no se sabe cuál es, por el nombre del .exe del perfil.
/// </summary>
public sealed class GameFront
{
    public interface IDesktop
    {
        /// <summary>Ventana que está delante (0 si ninguna).</summary>
        nint Foreground();
        uint ProcessOf(nint window);
        /// <summary>Ventana principal del juego, o 0 si todavía no la tiene.</summary>
        nint GameWindow(int pid, string? exe);
        /// <summary>Programa y título de una ventana, para el registro.</summary>
        string Describe(nint window);
        bool Minimized(nint window);
        void Restore(nint window);
        bool Activate(nint window);
    }

    /// <summary>Las pruebas ponen un escritorio de mentira.</summary>
    public static Func<IDesktop> Source = () => new WindowsDesktop();

    private readonly IDesktop _desktop;
    private readonly uint _self;
    private bool _done;

    public GameFront(IDesktop? desktop = null, uint? self = null)
    {
        _desktop = desktop ?? Source();
        _self = self ?? (uint)Environment.ProcessId;
    }

    /// <summary>Empieza una partida.</summary>
    public void Begin() => _done = false;

    public bool Done => _done;

    /// <summary>
    /// Se llama mientras el juego lleva un rato abierto sin haber estado nunca delante.
    /// Devuelve la línea para el registro si ha hecho algo.
    /// </summary>
    public string? Bring(int gamePid, string? gameExe)
    {
        if (_done) return null;
        if (string.IsNullOrWhiteSpace(gameExe) || !gameExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) gameExe = null;
        if (gamePid <= 0 && gameExe == null) return null;
        nint window = _desktop.GameWindow(gamePid, gameExe);
        if (window == 0) return null;                    // aún no ha abierto su ventana: se volverá a mirar
        nint front = _desktop.Foreground();
        if (front == window) { _done = true; return null; }
        if (front != 0 && _desktop.ProcessOf(front) != _self) return null;   // hay otro programa delante: no se toca
        _done = true;
        bool minimized = _desktop.Minimized(window);
        if (minimized) _desktop.Restore(window);
        string was = minimized ? "se había quedado minimizado" : "se había quedado detrás de TeknoParrot";
        return _desktop.Activate(window)
            ? "Ventana: el juego " + was + " al arrancar; se ha traído al frente"
            : "Ventana: el juego " + was + " al arrancar y Windows no ha dejado traerlo al frente (un clic en su botón de la barra de tareas)";
    }

    /// <summary>Qué hay delante ahora mismo, para decirlo en el registro cuando no es el juego.</summary>
    public string? InFront(int gamePid)
    {
        nint front = _desktop.Foreground();
        if (front == 0) return "ninguna ventana";
        uint pid = _desktop.ProcessOf(front);
        string what = _desktop.Describe(front);
        if (pid == _self) return what + " (el propio TeknoParrot)";
        if (gamePid > 0 && pid == (uint)gamePid) return what + " (es del juego, pero TeknoParrot no la toma por su ventana)";
        return what;
    }

    private sealed class WindowsDesktop : IDesktop
    {
        public nint Foreground() => GetForegroundWindow();

        public uint ProcessOf(nint window)
        {
            GetWindowThreadProcessId(window, out uint pid);
            return pid;
        }

        public nint GameWindow(int pid, string? exe)
        {
            nint found = 0;
            if (pid > 0)
            {
                try { using var game = Process.GetProcessById(pid); found = game.MainWindowHandle; }
                catch { }
                if (found != 0 || exe == null) return found;
            }
            if (exe == null) return 0;
            Process[] all;
            try { all = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)); }
            catch { return 0; }
            foreach (var process in all)
            {
                try { if (found == 0) found = process.MainWindowHandle; }
                catch { }
                finally { process.Dispose(); }
            }
            return found;
        }

        public string Describe(nint window)
        {
            string name = "?";
            try { using var owner = Process.GetProcessById((int)ProcessOf(window)); name = owner.ProcessName; }
            catch { }
            var title = new System.Text.StringBuilder(120);
            GetWindowText(window, title, title.Capacity);
            return title.Length == 0 ? name : name + " «" + title + "»";
        }

        public bool Minimized(nint window) => IsIconic(window);
        public void Restore(nint window) => ShowWindow(window, 9 /* SW_RESTORE */);
        public bool Activate(nint window) => SetForegroundWindow(window);

        [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, System.Text.StringBuilder title, int capacity);
        [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
        [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    }
}
