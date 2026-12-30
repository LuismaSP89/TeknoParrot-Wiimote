using System.Collections;
using System.Globalization;
using System.Reflection;
using TPWiimote.Bt;
using TPWiimote.Wii;

namespace TPWiimote.Hook;

/// <summary>
/// Puente con TeknoParrot. Corre dentro de TeknoParrotUi.exe: detecta cuándo hay un juego en marcha y
/// le entrega la posición de pistola y los botones de cada mando por el mismo camino que usa su propio
/// oyente de RawInput (los métodos que el oyente expone para sus pruebas), sin tocar ningún fichero suyo.
/// </summary>
public sealed class TpBridge
{
    private const string ListenerType = "TeknoParrotUi.Common.InputListening.InputListenerRawInput";
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private readonly Config _config;
    private readonly BtHost? _host;
    private readonly WiimoteManager? _manager;

    // Acceso por reflexión
    private bool _resolved, _usable;
    private FieldInfo? _killMe, _gameProfile, _encoderHandler, _window;
    private MethodInfo? _writeGun, _button;
    private PropertyInfo? _focus, _gamePid;
    private ulong _nextResolve, _nextPoll;
    // Seguimiento del foco del juego, solo para dejarlo dicho en el registro
    private ulong _sessionStart, _focusSince;
    private bool _focusNow;
    private bool? _focusLogged;
    private int _focusLines;
    private bool _windowSaid;

    // Juego en marcha
    private object? _listener, _stale;
    private string _profileName = "";
    private readonly Seat[] _seats = { new(), new(), new(), new() };
    private RumbleRules _rumble = new();

    // Vibración pedida por el propio juego (GameSignals): se lee de su memoria mientras dure la sesión
    public int QuietPresses = 60;              // pulsaciones sin ninguna señal del juego antes de volver a vibrar por botón
    private GameSignals? _signals;
    private int _attaching, _signalPresses;
    private ulong _nextAttach;
    private bool _signalMissingSaid;
    /// <summary>Cómo se abre la memoria del juego (las pruebas ponen una simulada).</summary>
    public Func<string, IGameMemory?> OpenGame = ProcessMemory.Find;

    private sealed class Seat
    {
        public object? GunRow;
        public string GunName = "";
        public readonly List<object>[] Rows = new List<object>[(int)VButton.Count];
        public readonly bool[] Down = new bool[(int)VButton.Count];
        public readonly Dictionary<object, int> Held = new(ReferenceEqualityComparer.Instance);
        public bool ShotOffscreen, LastB, RumbleShot, Rumbling;
        public WiiButtons LastOther, RumbleOther; // los demás botones que vibran ([Vibracion] botones)
        public WiiButtons LastButtons;
        public int SeenShots, SeenHits;           // avisos del juego ya atendidos
        public bool MotorWas;
        public float LastX = -1, LastY = -1;
        public ulong LastWrite;
        public Seat() { for (int i = 0; i < Rows.Length; i++) Rows[i] = new List<object>(); }
    }

    /// <summary>Escalado por Windows de los juegos de tamaño fijo ([Pantalla.Perfil]).</summary>
    public ScalingGuard? Guard;
    private readonly HdrKeeper _hdr = new();
    // Traer al frente al juego que se queda detrás de TeknoParrot al arrancar
    private readonly GameFront _front = new();
    private string? _gameExe;
    private bool _everFocus;
    private ulong _nextFront;
    private int _fronting;

    public string ProfileName => _profileName;
    public bool SessionActive => _listener != null;

    /// <summary>Arranque normal, dentro de TeknoParrotUi.</summary>
    public static void Start(string dir)
    {
        var thread = new Thread(() =>
        {
            try
            {
                Log.Open(Path.Combine(dir, "TPWiimote.log"));
                var config = Config.Load(dir);
                Log.Verbose = config.Verbose;
                Log.Info("TPWiimote cargado en " + (Environment.ProcessPath ?? "?") + " (.NET " + Environment.Version + ")");
                var host = new BtHost(config.Host);
                var manager = new WiimoteManager(host, config.Wii);
                var bridge = new TpBridge(config, host, manager);
                var layers = Environment.GetEnvironmentVariable("__COMPAT_LAYER") ?? "";
                if (layers.Contains("HighDpiAware", StringComparison.OrdinalIgnoreCase))
                    Log.Info("Pantalla: aviso, TeknoParrotUi.exe tiene puesto en Windows el ajuste de compatibilidad de PPP alto \"Aplicación\"; lo heredan los juegos y el escalado de [Pantalla] no tendrá efecto");
                try
                {
                    var tpDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? Path.GetDirectoryName(dir) ?? dir;
                    var guard = new ScalingGuard(() => File.Exists(config.IniPath) ? Ini.Load(config.IniPath) : Ini.Parse(Config.DefaultText), tpDir);
                    guard.Start();
                    bridge.Guard = guard;
                }
                catch (Exception ex) { Log.Info("Pantalla: el escalado de [Pantalla] no está disponible: " + ex.Message); } // los mandos, igualmente
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    try { bridge.EndSession("TeknoParrot se cierra"); host.Stop(); } catch { }
                };
                host.Start();
            }
            catch (Exception ex) { Log.Info("TPWiimote no pudo arrancar: " + ex); }
        })
        { IsBackground = true, Name = "TPWiimote-arranque" };
        thread.Start();
    }

    public TpBridge(Config config, BtHost? host, WiimoteManager? manager)
    {
        _config = config; _host = host; _manager = manager;
        if (manager != null)
        {
            manager.Updated = OnWiimote;
            manager.Disconnected = w => ReleaseSeat(w.Seat);
            manager.Idle = Poll;
        }
    }

    /// <summary>Busca en TeknoParrotUi.Common lo que hace falta. Se reintenta hasta que la DLL esté cargada.</summary>
    public bool Resolve(Assembly? common = null)
    {
        if (_resolved) return _usable;
        common ??= AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "TeknoParrotUi.Common");
        if (common == null) return false;
        _resolved = true;
        var missing = new List<string>();
        var type = common.GetType(ListenerType);
        if (type == null) missing.Add(ListenerType);
        else
        {
            _killMe = type.GetField("KillMe", Any); if (_killMe == null) missing.Add("KillMe");
            _gameProfile = type.GetField("_gameProfile", Any); if (_gameProfile == null) missing.Add("_gameProfile");
            _encoderHandler = type.GetField("_encoderHandler", Any); if (_encoderHandler == null) missing.Add("_encoderHandler");
            _writeGun = type.GetMethods(Any).FirstOrDefault(m => m.Name == "WriteGunPosition" && Matches(m, null, typeof(float), typeof(float)));
            if (_writeGun == null) missing.Add("WriteGunPosition");
            _button = type.GetMethods(Any).FirstOrDefault(m => m.Name == "HandleButtonForTests" && Matches(m, null, typeof(bool), typeof(string)));
            if (_button == null) missing.Add("HandleButtonForTests");
            _focus = type.GetProperty("HasInputFocus", Any); // opcional
            _window = type.GetField("_windowHandle", Any); // opcional
            // opcional: el proceso que TeknoParrot ha lanzado para el juego
            _gamePid = common.GetType("TeknoParrotUi.Common.InputListening.GameWindowTracker")?.GetProperty("GameProcessId", Any);
        }
        if (Guard != null)
            Log.Info(Guard.HookLaunch(common)
                ? "Pantalla: enganchado al lanzamiento de juegos (para el escalado de [Pantalla])"
                : "Pantalla: no se pudo enganchar al lanzamiento de juegos en esta versión; el escalado de [Pantalla] queda a cargo de la vigilancia del registro");
        _usable = missing.Count == 0;
        var version = common.GetName().Version?.ToString() ?? "?";
        if (_usable) Log.Info("TeknoParrotUi.Common " + version + " reconocido; esperando a que arranque un juego");
        else Log.Info("ESTA VERSIÓN DE TEKNOPARROT NO ES COMPATIBLE (TeknoParrotUi.Common " + version + "): falta " + string.Join(", ", missing) +
            ". Los mandos no harán nada hasta que se adapte TPWiimote; TeknoParrot funciona con normalidad.");
        return _usable;
    }

    private static bool Matches(MethodInfo method, params Type?[] parameters)
    {
        var actual = method.GetParameters();
        if (actual.Length != parameters.Length) return false;
        for (int i = 0; i < actual.Length; i++)
            if (parameters[i] != null && actual[i].ParameterType != parameters[i]) return false;
        return true;
    }

    // Unas 10 veces por segundo: ¿ha empezado o terminado un juego?
    private void Poll()
    {
        ulong now = Clock.Ms;
        if (now < _nextPoll) return;
        _nextPoll = now + 100;
        if (!_resolved)
        {
            if (now < _nextResolve) return;
            _nextResolve = now + 500;
            if (!Resolve()) return;
        }
        if (!_usable) return;
        try
        {
            bool killed = (bool)_killMe!.GetValue(null)!;
            var target = (_encoderHandler!.GetValue(null) as Delegate)?.Target;
            var profile = _gameProfile!.GetValue(null);
            if (killed || target == null || profile == null)
            {
                if (_listener != null) EndSession("el juego ha terminado");
                if (killed && target != null) _stale = target;
                return;
            }
            if (ReferenceEquals(target, _listener)) { WatchFocus(now); WatchFront(now); WatchSignals(now); return; }
            if (ReferenceEquals(target, _stale)) return;
            if (_listener != null) EndSession("cambio de juego");
            BeginSession(target, profile);
        }
        catch (Exception ex)
        {
            Log.Info("Error al consultar el estado de TeknoParrot: " + Unwrap(ex).Message);
            _nextPoll = now + 5000;
        }
    }

    /// <summary>
    /// TeknoParrot solo acepta la mira y los botones mientras la ventana del juego está en primer plano
    /// (igual que con el ratón). Si no lo está, los mandos parecen no funcionar: se deja dicho en el registro.
    /// </summary>
    private void WatchFocus(ulong now)
    {
        if (_focus == null || _listener == null || _focusLines >= 20) return;
        bool focus = _focus.GetValue(_listener) is true;
        if (focus != _focusNow) { _focusNow = focus; _focusSince = now; return; }
        if (_focusLogged == focus || now - _focusSince < 1500) return;
        // al arrancar, el juego tarda en abrir su ventana: no es noticia hasta pasados unos segundos
        if (!focus && _focusLogged == null && now - _sessionStart < 15000) return;
        _focusLogged = focus;
        ++_focusLines;
        string? inFront = null;
        if (!focus) try { inFront = _front.InFront(GamePid()); } catch { }
        Log.Info(focus
            ? "  La ventana del juego está en primer plano: mira y botones activos"
            : "  AVISO: la ventana del juego no está en primer plano; hasta que lo esté, TeknoParrot no acepta ni la mira ni los botones (Alt+Tab o un clic en el juego)"
              + (inFront == null ? "" : ". Delante está: " + inFront));
        if (focus && !_windowSaid) DescribeWindow();
    }

    /// <summary>
    /// Un juego que tarda en abrir su ventana puede quedarse minimizado detrás de TeknoParrot (ver GameFront).
    /// Si a los quince segundos no ha estado delante ni una vez, se le trae; una sola vez por partida.
    /// La búsqueda de su ventana va en otro hilo: no puede retrasar a los mandos.
    /// </summary>
    private int GamePid() { try { return _gamePid?.GetValue(null) is int pid ? pid : 0; } catch { return 0; } }

    private void WatchFront(ulong now)
    {
        if (_focus == null || _listener == null || _everFocus || _front.Done) return;
        if (_focus.GetValue(_listener) is true) { _everFocus = true; return; }
        ulong running = now - _sessionStart;
        if (running < 15000 || running > 180000 || now < _nextFront) return;
        _nextFront = now + 2000;
        if (Interlocked.CompareExchange(ref _fronting, 1, 0) != 0) return;
        var exe = _gameExe;
        var listener = _listener;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (ReferenceEquals(_listener, listener) && _front.Bring(GamePid(), exe) is { } said) Log.Info("  " + said);
            }
            catch (Exception ex) { Log.Debug("No se pudo traer al frente la ventana del juego: " + ex.Message); }
            finally { Volatile.Write(ref _fronting, 0); }
        });
    }

    /// <summary>
    /// Si este juego tiene ficha [Memoria], busca su proceso para leer de él la señal de vibración.
    /// La búsqueda va en otro hilo: no puede retrasar a los mandos.
    /// </summary>
    private void WatchSignals(ulong now)
    {
        var signals = _signals;
        if (signals == null || signals.Attached || now < _nextAttach) return;
        _nextAttach = now + (now - _sessionStart < 120000 ? 1000u : 5000u);
        // (si ya se leyó de él y ahora no está, es que el juego se ha cerrado: no es noticia)
        if (!_signalMissingSaid && !signals.EverAttached && now - _sessionStart > 45000)
        {
            _signalMissingSaid = true;
            Log.Info("  Vibración: no aparece el proceso " + signals.ProcessLabel + " del juego; mientras tanto, " + _rumble);
        }
        if (Interlocked.CompareExchange(ref _attaching, 1, 0) != 0) return;
        var open = OpenGame;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var memory = open(signals.ProcessName);
                if (memory == null) return;
                if (!signals.Accepts(memory.Path, out string md5))
                {
                    memory.Dispose();
                    if (ReferenceEquals(_signals, signals))
                    {
                        _signals = null;
                        Log.Info("  AVISO: el ejecutable del juego (MD5 " + md5 + ") no es la versión para la que está hecha la ficha [Memoria." + _profileName + "]; no se lee su memoria. Vibración: " + _rumble);
                        signals.Dispose();
                    }
                    return;
                }
                if (ReferenceEquals(_signals, signals) && signals.Attach(memory))
                    Log.Info("  Vibración: señal del juego localizada en " + memory.Name);
                else memory.Dispose();
            }
            catch (Exception ex) { Log.Debug("No se pudo abrir la memoria del juego: " + ex.Message); }
            finally { Volatile.Write(ref _attaching, 0); }
        });
    }

    private void DropSignals()
    {
        var signals = _signals;
        if (signals == null) return;
        _signals = null;
        var summary = signals.Summary();
        if (summary != null) Log.Info("  Señal de vibración del juego en esta sesión: " + summary);
        signals.Dispose();
    }

    /// <summary>Tamaño de la ventana del juego y quién la escala, una vez por sesión.</summary>
    private void DescribeWindow()
    {
        _windowSaid = true;
        if (_window?.GetValue(_listener) is not nint handle) return;
        var seen = ScalingGuard.Inspect(handle);
        if (seen is not { } w) return;
        bool wanted = ScalingGuard.Wants(_config.Ini, _profileName);
        bool full = w.width >= w.screenWidth && w.height >= w.screenHeight;
        Log.Info("  Ventana del juego: " + w.width + "x" + w.height + " en una pantalla de " + w.screenWidth + "x" + w.screenHeight +
                 (w.scaled ? "; la escala Windows" : "; el juego dibuja a su tamaño real"));
        if (wanted && !w.scaled)
            Log.Info("  AVISO: [Pantalla." + _profileName + "] pide que escale Windows, pero esta vez TeknoParrot ha arrancado el juego en alta resolución; cierra el juego y vuelve a abrirlo");
        else if (!wanted && !full && w.width * 3 < w.screenWidth * 2)
            Log.Info("  El juego no llena la pantalla. Si no tiene opción de resolución, prueba a añadir en TPWiimote.ini:  [Pantalla." + _profileName + "]  y debajo  escalado = windows");
    }

    /// <summary>Prepara el reparto de botones para el perfil que acaba de arrancar.</summary>
    public void BeginSession(object listener, object profile)
    {
        _config.Reload();
        Log.Verbose = _config.Verbose;
        _profileName = profile.GetType().GetProperty("ProfileName")?.GetValue(profile) as string ?? "";
        var rows = new List<object>();
        if (profile.GetType().GetProperty("JoystickButtons")?.GetValue(profile) is IEnumerable list)
            foreach (var row in list) if (row != null) rows.Add(row);

        // Un nombre puede repetirse en filas pensadas para otra API de entrada: se prefiere la visible con RawInput.
        var byName = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var mappingOf = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        foreach (var row in rows)
        {
            var type = row.GetType();
            var name = (type.GetProperty("ButtonName")?.GetValue(row) as string ?? "").Trim();
            mappingOf[row] = type.GetProperty("InputMapping")?.GetValue(row)?.ToString() ?? "";
            if (name.Length == 0) continue;
            bool hidden = type.GetProperty("HideWithRawInput")?.GetValue(row) is true;
            if (!byName.ContainsKey(name) || !hidden) byName[name] = row;
        }
        var rules = ButtonRules.FromIni(_config.Ini, _profileName);
        _rumble = RumbleRules.FromIni(_config.Ini, _profileName, _config.RumbleMs);
        DropSignals();
        _signalPresses = 0; _nextAttach = 0; _signalMissingSaid = false;
        var signalErrors = new List<string>();
        if (_rumble.Mode != RumbleRules.Kind.Off && _rumble.Source != RumbleRules.Origin.Button)
        {
            var found = GameSignals.FromIni(_config.Ini, _profileName);
            if (found != null)
            {
                signalErrors.AddRange(found.Errors);
                if (found.Count != 0) _signals = found;
            }
        }
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = byName.Keys.ToList();
        Log.Info("Juego en marcha: perfil \"" + _profileName + "\"");
        _sessionStart = _focusSince = Clock.Ms; _focusNow = false; _focusLogged = null; _focusLines = 0; _windowSaid = false;
        _everFocus = false; _nextFront = 0; _gameExe = null; _front.Begin();
        for (int s = 0; s < 4; s++)
        {
            var seat = _seats[s];
            seat.Held.Clear(); Array.Clear(seat.Down); seat.ShotOffscreen = false; seat.LastB = false; seat.LastX = seat.LastY = -1;
            seat.LastOther = seat.RumbleOther = WiiButtons.None;
            seat.LastButtons = WiiButtons.None; seat.SeenShots = seat.SeenHits = 0; seat.MotorWas = false;
            string gunMapping = "P" + (s + 1) + "LightGun";
            seat.GunRow = rows.FirstOrDefault(r => mappingOf[r] == gunMapping);
            seat.GunName = seat.GunRow == null ? "" : seat.GunRow.GetType().GetProperty("ButtonName")?.GetValue(seat.GunRow) as string ?? gunMapping;
            var summary = new List<string>();
            if (seat.GunRow != null) { summary.Add("puntero -> " + seat.GunName); used.Add(seat.GunName.Trim()); }
            for (int b = 0; b < (int)VButton.Count; b++)
            {
                seat.Rows[b].Clear();
                foreach (var name in rules.Resolve((VButton)b, s + 1, names))
                {
                    seat.Rows[b].Add(byName[name]);
                    used.Add(name);
                }
                if (seat.Rows[b].Count != 0) summary.Add(ButtonRules.Keys[b] + " -> " + string.Join(" + ", rules.Resolve((VButton)b, s + 1, names)));
            }
            if (summary.Count != 0) Log.Info("  Mando " + (s + 1) + ": " + string.Join("; ", summary));
            else if (s < 2) Log.Info("  Mando " + (s + 1) + ": este juego no tiene nada que asignarle");
        }
        var free = names.Where(n => !used.Contains(n) && !IsAxisRow(mappingOf[byName[n]])).ToList();
        if (free.Count != 0) Log.Info("  Botones del juego sin asignar a los mandos: " + string.Join(", ", free));
        if (_seats.All(seat => seat.GunRow == null)) Log.Info("  Aviso: este perfil no tiene pistolas (Player N Light Gun); solo se enviarán botones");
        foreach (var error in signalErrors) Log.Info("  AVISO: [Memoria." + _profileName + "] " + error);
        if (_signals == null) Log.Info("  Vibración: " + _rumble);
        else Log.Info("  Vibración: la marca el propio juego (se lee de la memoria de " + _signals.ProcessLabel +
                      (_signals.FromUserIni ? ", ficha de TPWiimote.ini" : "") +
                      (_rumble.Source == RumbleRules.Origin.Both ? ") y, además, los botones: " : "). Hasta localizarla, o si no da señal: ") + _rumble);
        if (ScalingGuard.Wants(_config.Ini, _profileName)) Log.Info("  Pantalla: se ha pedido que Windows escale este juego hasta llenar la pantalla");
        var gameExe = profile.GetType().GetProperty("GamePath")?.GetValue(profile) as string;
        if (string.IsNullOrWhiteSpace(gameExe) || !Path.IsPathRooted(gameExe)) gameExe = Guard?.GamePath(_profileName);
        _gameExe = gameExe;
        if (VideoCodecs.Ensure(gameExe) is { } video) Log.Info("  " + video);
        _hdr.Begin();
        _listener = listener;
    }

    private static bool IsAxisRow(string mapping)
    {
        return mapping.StartsWith("Analog", StringComparison.Ordinal) || mapping.Contains("Relative", StringComparison.Ordinal) ||
               mapping.Contains("LightGun", StringComparison.Ordinal) || mapping.StartsWith("JvsTwoAnalog", StringComparison.Ordinal);
    }

    public void EndSession(string reason)
    {
        if (_listener == null) return;
        for (int s = 0; s < 4; s++) ReleaseSeat(s);
        DropSignals();
        _stale = _listener;
        _listener = null;
        Log.Info("Fin de la sesión de juego (" + reason + ")");
        _hdr.End();
    }

    private void ReleaseSeat(int index)
    {
        if (index < 0 || index >= 4) return;
        var seat = _seats[index];
        if (_listener != null)
            foreach (var row in seat.Held.Keys.ToList())
            {
                try { _button!.Invoke(_listener, new object?[] { row, false, DeviceName(index) }); } catch { }
            }
        seat.Held.Clear(); Array.Clear(seat.Down); seat.ShotOffscreen = false; seat.LastB = false;
        seat.RumbleShot = seat.Rumbling = false; // la ráfaga se apaga sola al dejar de pedirla
        seat.LastOther = seat.RumbleOther = WiiButtons.None;
        seat.LastButtons = WiiButtons.None; seat.MotorWas = false;
    }

    private static string DeviceName(int seat) => "Wiimote " + (seat + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>Estado nuevo de un mando: se traduce a posición de pistola y botones del juego.</summary>
    public void OnWiimote(Wiimote w)
    {
        var listener = _listener;
        if (listener == null || w.Seat < 0 || w.Seat >= 4) return;
        var seat = _seats[w.Seat];
        try
        {
            ulong now = Clock.Ms;
            bool? focusKnown = null;
            bool Focus() => focusKnown ??= _focus == null || _focus.GetValue(listener) is true;

            // La señal del propio juego manda mientras responda. Si no hay ficha, si el proceso todavía no
            // se ha localizado o si tras muchas pulsaciones no ha dado ningún aviso, vibra por botón.
            var signals = _signals;
            bool attached = signals != null && signals.Attached;
            if (attached) signals!.Sample(now);
            var newly = w.Buttons & ~seat.LastButtons;
            seat.LastButtons = w.Buttons;
            // (con "origen = ambos" los botones ya vibran siempre: no hay nada de lo que avisar)
            if (attached && signals!.Total == 0 && _rumble.Source != RumbleRules.Origin.Both &&
                (newly & _rumble.Buttons) != 0 && Focus() && ++_signalPresses == QuietPresses)
                Log.Info("  AVISO: tras " + QuietPresses + " pulsaciones el juego no ha dado ninguna señal de vibración; se vibra por botón (si empieza a darla, se vuelve a ella)");
            bool live = attached && (signals!.Total != 0 || _signalPresses < QuietPresses);
            bool byButton = _rumble.Mode != RumbleRules.Kind.Off && (!live || _rumble.Source == RumbleRules.Origin.Both);

            bool b = (w.Buttons & WiiButtons.B) != 0;
            if (b && !seat.LastB)
            {
                // El disparo se decide al apretar: fuera de pantalla (recarga) o normal.
                seat.ShotOffscreen = w.HasData && w.Offscreen && seat.Rows[(int)VButton.OffscreenShot].Count != 0;
                // Vibra si ese disparo llega al juego: con el foco en él y sin ser una recarga (salvo que se pida).
                seat.RumbleShot = byButton && (_rumble.Buttons & WiiButtons.B) != 0 &&
                                  (!seat.ShotOffscreen || _rumble.OffscreenShots) && Focus();
                if (seat.RumbleShot && _rumble.Mode == RumbleRules.Kind.Pulse) w.Rumble(_rumble.OnMs);
            }
            seat.LastB = b;
            // Los demás botones que se hayan pedido en [Vibracion] botones (la aspiradora de Luigi's Mansion en A)
            var other = byButton ? w.Buttons & _rumble.Buttons & ~WiiButtons.B : WiiButtons.None;
            var pressed = other & ~seat.LastOther;
            seat.LastOther = other;
            seat.RumbleOther &= other;
            if (pressed != 0 && Focus())
            {
                seat.RumbleOther |= pressed;
                if (_rumble.Mode == RumbleRules.Kind.Pulse) w.Rumble(_rumble.OnMs);
            }

            bool motorGame = false;
            if (attached)
            {
                int shots = signals!.Shots(w.Seat), hits = signals.Hits(w.Seat);
                bool motor = signals.Motor(w.Seat), held = signals.HitHeld(w.Seat);
                // Vibra siempre que el juego lo pida y tenga el foco, se esté usando ese mando o no: el autor
                // prefirió quitar el filtro que "dormía" los mandos quietos (ver DESARROLLO.md, 5.1).
                if (live && _rumble.Mode != RumbleRules.Kind.Off && (motor || held || shots != seat.SeenShots || hits != seat.SeenHits) &&
                    Focus())
                {
                    if (hits != seat.SeenHits || held) w.Rumble(_rumble.HitMs); // seguido mientras dure la señal
                    else if (shots != seat.SeenShots) w.Rumble(_rumble.OnMs);
                    if (motor)
                    {
                        if (_rumble.Mode == RumbleRules.Kind.Burst) motorGame = true;
                        else if (!seat.MotorWas) w.Rumble(_rumble.OnMs);
                    }
                    if (Log.Verbose && (hits != seat.SeenHits || shots != seat.SeenShots || motor != seat.MotorWas))
                        Log.Debug("Mando " + (w.Seat + 1) + " señal del juego: " + (hits != seat.SeenHits ? "golpe " : "") +
                                  (shots != seat.SeenShots ? "disparo " : "") + (motor != seat.MotorWas ? (motor ? "motor encendido" : "motor apagado") : ""));
                }
                seat.SeenShots = shots; seat.SeenHits = hits; seat.MotorWas = motor;
            }

            if (_rumble.Mode == RumbleRules.Kind.Burst)
            {
                bool burst = (byButton && ((b && seat.RumbleShot) || seat.RumbleOther != 0)) || motorGame;
                if (burst) w.RumblePattern(_rumble.OnMs, _rumble.OffMs, 250);
                else if (seat.Rumbling) w.StopRumblePattern();
                seat.Rumbling = burst;
            }

            if (seat.GunRow != null && w.PointerValid && !w.Offscreen)
            {
                if (w.PointerX != seat.LastX || w.PointerY != seat.LastY || now - seat.LastWrite > 250)
                {
                    if (Focus())
                    {
                        _writeGun!.Invoke(listener, new object[] { seat.GunRow, w.PointerX, w.PointerY });
                        seat.LastX = w.PointerX; seat.LastY = w.PointerY; seat.LastWrite = now;
                    }
                }
            }

            Set(seat, w, VButton.A, (w.Buttons & WiiButtons.A) != 0);
            Set(seat, w, VButton.B, b && !seat.ShotOffscreen);
            Set(seat, w, VButton.OffscreenShot, b && seat.ShotOffscreen);
            Set(seat, w, VButton.Plus, (w.Buttons & WiiButtons.Plus) != 0);
            Set(seat, w, VButton.Minus, (w.Buttons & WiiButtons.Minus) != 0);
            Set(seat, w, VButton.Home, (w.Buttons & WiiButtons.Home) != 0);
            Set(seat, w, VButton.One, (w.Buttons & WiiButtons.One) != 0);
            Set(seat, w, VButton.Two, (w.Buttons & WiiButtons.Two) != 0);
            Set(seat, w, VButton.Up, (w.Buttons & WiiButtons.Up) != 0);
            Set(seat, w, VButton.Down, (w.Buttons & WiiButtons.Down) != 0);
            Set(seat, w, VButton.Left, (w.Buttons & WiiButtons.Left) != 0);
            Set(seat, w, VButton.Right, (w.Buttons & WiiButtons.Right) != 0);
            Set(seat, w, VButton.Shake, w.HasData && w.Shake);
            Set(seat, w, VButton.Offscreen, w.HasData && w.Offscreen);
        }
        catch (Exception ex)
        {
            Log.Info("Error al enviar la entrada a TeknoParrot: " + Unwrap(ex));
            _stale = listener;
            _listener = null;
        }
    }

    private void Set(Seat seat, Wiimote w, VButton button, bool down)
    {
        int index = (int)button;
        if (seat.Down[index] == down) return;
        seat.Down[index] = down;
        foreach (var row in seat.Rows[index])
        {
            // Varios botones del mando pueden ir al mismo botón del juego: solo se suelta cuando se sueltan todos.
            seat.Held.TryGetValue(row, out var count);
            int next = Math.Max(0, count + (down ? 1 : -1));
            if (next == 0) seat.Held.Remove(row); else seat.Held[row] = next;
            if ((count == 0) != (next == 0))
                _button!.Invoke(_listener, new object?[] { row, next != 0, DeviceName(w.Seat) });
        }
        if (Log.Verbose && seat.Rows[index].Count != 0) Log.Debug("Mando " + (w.Seat + 1) + " " + ButtonRules.Keys[index] + (down ? " pulsado" : " soltado"));
    }

    private static Exception Unwrap(Exception ex) => ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
}
