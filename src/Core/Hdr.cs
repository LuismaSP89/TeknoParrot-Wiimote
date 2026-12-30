using System.Runtime.InteropServices;

namespace TPWiimote;

/// <summary>
/// Hay juegos que cambian de verdad el modo de la pantalla (Jurassic Park: 1360x768, con el
/// ChangeDisplaySettings de toda la vida) en vez de dibujar sobre el escritorio. Windows quita el HDR en
/// ese cambio y, al volver al escritorio, no lo repone: hay que ir a Configuración a activarlo otra vez.
/// Esto apunta qué pantallas tenían el HDR puesto al empezar el juego y, al terminar, lo vuelve a activar
/// en las que Windows lo haya quitado. Solo repone lo que el usuario tenía; si no usaba HDR, no hace nada.
/// Durante el juego no toca nada: activarlo con el juego abierto hace que Windows devuelva la pantalla a
/// la resolución del escritorio y el juego se quede dibujando en una esquina (probado y retirado).
/// </summary>
public sealed class HdrKeeper
{
    public readonly record struct Screen(long Adapter, uint Target, bool Supported, bool Enabled);

    public interface IScreens
    {
        List<Screen> Read();
        bool Enable(Screen screen);
    }

    /// <summary>De dónde se lee y dónde se activa. Las pruebas ponen pantallas de mentira.</summary>
    public static Func<IScreens> Source = () => new WindowsScreens();

    private readonly IScreens _screens;
    private readonly object _sync = new();
    private List<Screen> _had = new();
    private bool _pending;
    private int _watch;

    public HdrKeeper(IScreens? screens = null) => _screens = screens ?? Source();

    private static bool Same(Screen a, Screen b) => a.Adapter == b.Adapter && a.Target == b.Target;

    /// <summary>Al empezar un juego: qué pantallas tienen el HDR puesto.</summary>
    public void Begin()
    {
        lock (_sync)
        {
            ++_watch;   // si aún se estaba reponiendo el de la partida anterior, se deja; lo pendiente no se olvida
            List<Screen> now;
            try { now = _screens.Read().Where(s => s.Enabled).ToList(); } catch { now = new(); }
            if (_pending) now.AddRange(_had.Where(h => !now.Any(n => Same(n, h))));
            _had = now;
            _pending = false;
        }
    }

    /// <summary>
    /// Repone el HDR en las pantallas que lo tenían al empezar y ahora lo admiten pero lo tienen quitado.
    /// Devuelve cuántas ha repuesto.
    /// </summary>
    public int Restore()
    {
        lock (_sync)
        {
            if (_had.Count == 0) return 0;
            int restored = 0;
            try
            {
                var now = _screens.Read();
                foreach (var had in _had)
                    foreach (var screen in now)
                        if (Same(screen, had) && screen.Supported && !screen.Enabled && _screens.Enable(screen)) ++restored;
            }
            catch { }
            return restored;
        }
    }

    /// <summary>
    /// Al terminar el juego: mira durante unos segundos (la pantalla tarda en volver a su modo) y repone
    /// el HDR si hace falta. No espera: lo hace en un hilo aparte.
    /// </summary>
    public void End(int watchMs = 12000, int stepMs = 250)
    {
        int id;
        lock (_sync)
        {
            if (_had.Count == 0) return;
            id = ++_watch;
            _pending = true;
        }
        var thread = new Thread(() =>
        {
            ulong until = Clock.Ms + (ulong)watchMs;
            int times = 0;
            while (true)
            {
                lock (_sync) if (id != _watch) return;   // ha empezado otro juego
                if (Restore() != 0 && ++times == 1) Log.Info("Pantalla: Windows había quitado el HDR al cambiar el juego el modo de la pantalla; se ha vuelto a activar");
                if (times >= 3 || Clock.Ms >= until) break;
                Thread.Sleep(stepMs);
            }
            lock (_sync) if (id == _watch) _pending = false;
        }) { IsBackground = true, Name = "TPWiimote-hdr" };
        thread.Start();
    }

    // ---- Windows ----

    /// <summary>Lo que dice Windows ahora mismo (solo lee).</summary>
    public static List<Screen> ReadSystem() => new WindowsScreens().Read();

    private sealed class WindowsScreens : IScreens
    {
        public List<Screen> Read()
        {
            var result = new List<Screen>();
            if (GetDisplayConfigBufferSizes(OnlyActivePaths, out uint pathCount, out uint modeCount) != 0) return result;
            var paths = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];
            if (QueryDisplayConfig(OnlyActivePaths, ref pathCount, paths, ref modeCount, modes, 0) != 0) return result;
            for (int i = 0; i < pathCount; i++)
            {
                var target = paths[i].Target;
                var header = new Header { AdapterId = target.AdapterId, Id = target.Id };
                // Windows 11 24H2 separa el HDR del color automático; antes solo había "color avanzado"
                var newer = new ColorInfo2 { Header = header };
                newer.Header.Type = GetAdvancedColorInfo2; newer.Header.Size = (uint)Marshal.SizeOf<ColorInfo2>();
                if (DisplayConfigGetDeviceInfo(ref newer) == 0)
                {
                    // "Activado" es que la pantalla esté de verdad en HDR (modo de color 2). El bit 5, "el usuario
                    // lo quiere", no vale: tras el cambio de modo de un juego Windows lo deja a 1 con la pantalla en SDR.
                    result.Add(new Screen(target.AdapterId, target.Id, (newer.Value & 0x10) != 0, newer.ActiveColorMode == ColorModeHdr));
                    continue;
                }
                var older = new ColorInfo { Header = header };
                older.Header.Type = GetAdvancedColorInfo; older.Header.Size = (uint)Marshal.SizeOf<ColorInfo>();
                if (DisplayConfigGetDeviceInfo(ref older) == 0)
                    result.Add(new Screen(target.AdapterId, target.Id, (older.Value & 1) != 0 && (older.Value & 8) == 0, (older.Value & 2) != 0));
            }
            return result;
        }

        public bool Enable(Screen screen)
        {
            foreach (uint type in new[] { SetHdrState, SetAdvancedColorState })
            {
                var state = new SetState { Header = new Header { Type = type, Size = (uint)Marshal.SizeOf<SetState>(), AdapterId = screen.Adapter, Id = screen.Target }, Value = 1 };
                if (DisplayConfigSetDeviceInfo(ref state) == 0) return true;
            }
            return false;
        }

        private const uint OnlyActivePaths = 2;
        private const uint ColorModeHdr = 2;
        private const uint GetAdvancedColorInfo = 9, SetAdvancedColorState = 10, GetAdvancedColorInfo2 = 15, SetHdrState = 16;

        [StructLayout(LayoutKind.Sequential)] private struct Rational { public uint Numerator, Denominator; }
        [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct PathSource { public long AdapterId; public uint Id, ModeInfoIdx, StatusFlags; }
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PathTarget
        {
            public long AdapterId; public uint Id, ModeInfoIdx, OutputTechnology, Rotation, Scaling; public Rational RefreshRate;
            public uint ScanLineOrdering; public int TargetAvailable; public uint StatusFlags;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct PathInfo { public PathSource Source; public PathTarget Target; public uint Flags; }
        [StructLayout(LayoutKind.Sequential, Size = 64)] private struct ModeInfo { public uint InfoType, Id; }
        [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct Header { public uint Type, Size; public long AdapterId; public uint Id; }
        [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct ColorInfo { public Header Header; public uint Value, ColorEncoding, BitsPerColorChannel; }
        [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct ColorInfo2 { public Header Header; public uint Value, ColorEncoding, BitsPerColorChannel, ActiveColorMode; }
        [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct SetState { public Header Header; public uint Value; }

        [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths, ref uint modeCount, [Out] ModeInfo[] modes, nint topology);
        [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref ColorInfo info);
        [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref ColorInfo2 info);
        [DllImport("user32.dll")] private static extern int DisplayConfigSetDeviceInfo(ref SetState info);
    }
}
