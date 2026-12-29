using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace TPWiimote;

/// <summary>
/// Juegos que solo dibujan a un tamaño fijo (Luigi's Mansion: 1920x1080) y que en una pantalla mayor
/// salen en una esquina. La salida es que Windows los escale, que es lo que hace con cualquier programa
/// que no declara alta resolución; pero TeknoParrot, cada vez que lanza un juego, marca el ejecutable
/// del juego y el de su cargador como "alta resolución" en los ajustes de compatibilidad de Windows
/// (HKCU\...\AppCompatFlags\Layers), y la marca del cargador la hereda el juego y manda sobre la suya.
/// Esto vigila esa clave y, para los perfiles que lo piden en [Pantalla.Perfil], vuelve a dejar las dos
/// marcas en "que escale Windows" en el momento en que TeknoParrot las escribe, antes de que arranque
/// el cargador. No toca nada de TeknoParrot.
/// </summary>
public sealed class ScalingGuard
{
    public const string LayersPath = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    private const string Wanted = "~ DPIUNAWARE";
    private static readonly string[] Ours = { "~", "HIGHDPIAWARE", "DPIUNAWARE", "GDIDPISCALING" };

    private readonly Func<Ini> _ini;
    private readonly string _tpDir, _layers;
    private readonly object _sync = new();
    private ulong _loaderUntil;
    private List<(string profile, string game)> _targets = new();
    private int _lines;
    private volatile bool _stop;

    /// <param name="ini">Lee el TPWiimote.ini (se consulta cada vez, para no tener que cerrar TeknoParrot).</param>
    /// <param name="tpDir">Carpeta de TeknoParrot (la de TeknoParrotUi.exe).</param>
    /// <param name="layersPath">Solo para las pruebas: otra clave de HKCU en vez de la de Windows.</param>
    public ScalingGuard(Func<Ini> ini, string tpDir, string? layersPath = null)
    {
        _ini = ini; _tpDir = Path.GetFullPath(tpDir); _layers = layersPath ?? LayersPath;
    }

    /// <summary>Perfiles con "escalado = windows" en su sección [Pantalla.Perfil].</summary>
    public static List<string> Profiles(Ini ini)
    {
        var result = new List<string>();
        foreach (var name in ini.SectionNames)
        {
            if (!name.StartsWith("Pantalla.", StringComparison.OrdinalIgnoreCase)) continue;
            var mode = (ini.Get(name, "escalado") ?? "").Trim().ToLowerInvariant();
            if (mode is "windows" or "sistema" or "system" or "1" or "si" or "sí") result.Add(name["Pantalla.".Length..].Trim());
        }
        return result;
    }

    public static bool Wants(Ini ini, string profile) =>
        Profiles(ini).Any(p => string.Equals(p, profile, StringComparison.OrdinalIgnoreCase));

    /// <summary>Ejecutable del juego según el perfil del usuario en TeknoParrot (UserProfiles\Perfil.xml).</summary>
    public string? GamePath(string profile)
    {
        try
        {
            var file = Path.Combine(_tpDir, "UserProfiles", profile + ".xml");
            if (!File.Exists(file)) return null;
            var match = Regex.Match(File.ReadAllText(file), "<GamePath>(.*?)</GamePath>", RegexOptions.Singleline);
            var path = match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : "";
            return path.Length == 0 ? null : Full(path);
        }
        catch { return null; }
    }

    private string Full(string path)
    {
        try { return Path.GetFullPath(path, _tpDir); } catch { return path; }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool AsksHighDpi(string value) =>
        value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(t => Same(t, "HIGHDPIAWARE"));

    private static string Fixed(string value)
    {
        var rest = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => !Ours.Any(o => Same(o, t))).ToList();
        return rest.Count == 0 ? Wanted : Wanted + " " + string.Join(" ", rest);
    }

    /// <summary>
    /// Repasa la clave. Devuelve cuántas marcas ha cambiado. launching = false (al abrir TeknoParrot) deja
    /// preparada la del juego pero no toca las de los cargadores, que son comunes a todos los juegos.
    /// </summary>
    public int Apply(bool launching = true, bool refresh = true)
    {
        lock (_sync)
        {
            int changed = 0;
            var said = new List<string>();   // al registro, después: lo primero es dejar las marcas corregidas
            try
            {
                if (refresh) Refresh();
                if (_targets.Count == 0) return 0;
                using var key = Registry.CurrentUser.CreateSubKey(_layers, true);
                if (key == null) return 0;
                var names = key.GetValueNames();
                foreach (var (profile, game) in _targets)
                {
                    foreach (var name in names)
                    {
                        if (!Same(Full(name), game) || key.GetValue(name) is not string value || !AsksHighDpi(value)) continue;
                        key.SetValue(name, Fixed(value), RegistryValueKind.String);
                        ++changed;
                        if (launching) _loaderUntil = Clock.Ms + 3000;
                        said.Add("Pantalla: \"" + profile + "\" -> Windows escalará " + Path.GetFileName(game) + " hasta llenar la pantalla");
                    }
                }
                // El cargador de TeknoParrot (cores\...\BudgieLoader.exe y compañía): su marca la hereda el juego.
                // Solo en los segundos que siguen al arranque de uno de estos juegos; TeknoParrot la repone
                // en cada lanzamiento, así que los demás juegos no se enteran.
                if (Clock.Ms < _loaderUntil)
                {
                    var cores = Path.Combine(_tpDir, "cores") + Path.DirectorySeparatorChar;
                    foreach (var name in names)
                    {
                        if (!Full(name).StartsWith(cores, StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.GetValue(name) is not string value || !AsksHighDpi(value)) continue;
                        key.SetValue(name, Fixed(value), RegistryValueKind.String);
                        ++changed;
                        said.Add("Pantalla: y también el cargador " + Path.GetFileName(name) + " (solo para este arranque)");
                    }
                }
            }
            catch (Exception ex) { said.Add("Pantalla: no se pudo ajustar el escalado: " + ex.Message); }
            foreach (var line in said) Say(line);
            return changed;
        }
    }

    /// <summary>
    /// Qué juegos hay que vigilar (lee el ini y los perfiles). Aparte de Apply para que la corrección,
    /// que tiene que adelantarse al arranque del cargador, no pierda tiempo leyendo ficheros.
    /// </summary>
    public void Refresh()
    {
        lock (_sync)
        {
            try
            {
                var targets = new List<(string, string)>();
                foreach (var profile in Profiles(_ini()))
                    if (GamePath(profile) is { } game) targets.Add((profile, game));
                _targets = targets;
            }
            catch { }
        }
    }

    // ---- Enganche al lanzamiento de TeknoParrot ----
    // La vigilancia del registro reacciona en torno a 1 ms, pero es una carrera contra el arranque del
    // cargador. TeknoParrot, entre que escribe las marcas y que lanza el proceso, apunta el nombre del
    // cargador en un conjunto suyo (GameWindowTracker.ProcessNames): poniéndole a ese conjunto un
    // comparador propio, la corrección se hace en ese momento exacto, en el hilo que va a lanzar el juego.

    private sealed class TapComparer : IEqualityComparer<string>
    {
        private readonly Action<string> _tap;
        public TapComparer(Action<string> tap) => _tap = tap;
        public bool Equals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode(string text)
        {
            try { _tap(text); } catch { }
            return StringComparer.OrdinalIgnoreCase.GetHashCode(text);
        }
    }

    private string _lastName = "";
    private ulong _lastTap;
    public int Taps;

    private void OnTrackerName(string name)
    {
        // El oyente de TeknoParrot consulta el conjunto varias veces por segundo con el mismo nombre
        ulong now = Clock.Ms;
        if (name == _lastName && now - _lastTap < 1000) return;
        _lastName = name; _lastTap = now;
        ++Taps;
        Apply(launching: true, refresh: false);
    }

    /// <summary>Devuelve false si esta versión de TeknoParrot o de .NET no lo permite (queda la vigilancia).</summary>
    public bool HookLaunch(System.Reflection.Assembly common)
    {
        try
        {
            const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                                                       System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
            var tracker = common.GetType("TeknoParrotUi.Common.InputListening.GameWindowTracker");
            var sync = tracker?.GetField("Sync", any)?.GetValue(null);
            var comparer = typeof(HashSet<string>).GetField("_comparer", any);
            if (tracker?.GetField("ProcessNames", any)?.GetValue(null) is not HashSet<string> names || sync == null ||
                comparer == null || !comparer.FieldType.IsAssignableFrom(typeof(TapComparer))) return false;
            lock (sync)
            {
                if (comparer.GetValue(names) is TapComparer) return true;
                var kept = names.ToArray();
                names.Clear();
                comparer.SetValue(names, new TapComparer(OnTrackerName));
                foreach (var name in kept) names.Add(name);
            }
            return true;
        }
        catch { return false; }
    }

    private void Say(string text)
    {
        if (++_lines <= 60) Log.Info(text);
    }

    /// <summary>Vigila la clave en un hilo propio hasta que termine el proceso (o Stop, en las pruebas).</summary>
    public void Start()
    {
        var thread = new Thread(Watch) { IsBackground = true, Name = "TPWiimote-escalado", Priority = ThreadPriority.Highest };
        thread.Start();
    }

    public void Stop() => _stop = true;

    private void Watch()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(_layers, true);
            if (key == null) return;
            using var changedEvent = new AutoResetEvent(false);
            bool first = true;
            while (!_stop)
            {
                // Primero se arma el aviso y luego se mira, para no perder un cambio entre medias.
                int error = RegNotifyChangeKeyValue(key.Handle, false, NotifyName | NotifyLastSet | NotifyThreadAgnostic,
                    changedEvent.SafeWaitHandle, true);
                Apply(!first, refresh: first);
                first = false;
                if (error != 0) { Thread.Sleep(200); Refresh(); continue; } // sin avisos: se mira a intervalos
                while (!_stop && !changedEvent.WaitOne(2000)) Refresh();
            }
        }
        catch (Exception ex) { Log.Info("Pantalla: la vigilancia del escalado se ha parado: " + ex.Message); }
    }

    private const int NotifyName = 1, NotifyLastSet = 4, NotifyThreadAgnostic = 0x10000000;

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool subtree, int filter, SafeWaitHandle evt, bool async);

    // ---- Lo que se puede saber de la ventana del juego, para dejarlo dicho en el registro ----

    /// <summary>
    /// Cómo ha quedado la ventana del juego: null si no se puede saber. scaled = Windows la está escalando
    /// (el proceso del juego no declara alta resolución); el tamaño es el que ocupa de verdad en pantalla.
    /// </summary>
    public static (bool scaled, int width, int height, int screenWidth, int screenHeight)? Inspect(nint window)
    {
        try
        {
            if (window == 0 || !GetWindowRect(window, out var r)) return null;
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(MonitorFromWindow(window, 2), ref info)) return null;
            GetWindowThreadProcessId(window, out uint pid);
            nint process = OpenProcess(0x1000, false, pid);
            if (process == 0) return null;
            int awareness;
            try { if (GetProcessDpiAwareness(process, out awareness) != 0) return null; }
            finally { CloseHandle(process); }
            return (awareness == 0, r.Right - r.Left, r.Bottom - r.Top,
                    info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top);
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor, Work; public int Flags; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(int access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("shcore.dll")] private static extern int GetProcessDpiAwareness(nint process, out int awareness);
}
