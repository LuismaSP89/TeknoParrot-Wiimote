using System.Globalization;
using TPWiimote.Bt;
using TPWiimote.Hook;
using TPWiimote.Wii;

namespace TPWiimote.Tests;

/// <summary>
/// Pruebas sin hardware. Uso: TPWiimote.Tests &lt;carpeta de trabajo vacía&gt; [carpeta de TeknoParrot]
/// No abre TeknoParrot ni escribe nada en su carpeta: solo carga su DLL de entrada para comprobar que
/// el puente le entrega bien la puntería y los botones.
/// </summary>
internal static class Program
{
    private static int _failures, _checks;
    private static readonly List<string> LogLines = new();

    private static void Check(bool ok, string what)
    {
        _checks++;
        if (!ok) _failures++;
        Console.WriteLine((ok ? "   ok     " : "   FALLO  ") + what);
    }

    private static bool WaitFor(Func<bool> condition, int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return true;
            Thread.Sleep(10);
        }
        return condition();
    }

    private static bool Logged(string text) { lock (LogLines) return LogLines.Any(l => l.Contains(text, StringComparison.Ordinal)); }
    private static string F(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);

    private static int Main(string[] args)
    {
        if (args.Length < 1) { Console.WriteLine("Falta la carpeta de trabajo"); return 2; }
        string work = Path.GetFullPath(args[0]);
        string? tp = args.Length > 1 ? args[1] : null;
        Directory.CreateDirectory(work);
        Log.Open(Path.Combine(work, "pruebas.log"));
        Log.Sink = line => { lock (LogLines) LogLines.Add(line); Console.WriteLine("        | " + line); };

        try
        {
            Geometry();
            Files();
            Scaling(work);
            Signals();
            EndToEnd(work, tp);
        }
        catch (Exception ex)
        {
            Console.WriteLine("EXCEPCIÓN: " + ex);
            _failures++;
        }
        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? "TODO BIEN: " + _checks + " comprobaciones" : "FALLOS: " + _failures + " de " + _checks);
        return _failures == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------------------------------------

    /// <summary>Memoria de un juego de mentira: lo que se escriba aquí es lo que "lee" TPWiimote.</summary>
    private sealed class FakeMemory : IGameMemory
    {
        private readonly Dictionary<ulong, byte> _bytes = new();
        public string Name => "juego simulado";
        public ulong Base { get; set; } = 0x140000000;
        public string? Path { get; set; }
        public bool Alive { get; set; } = true;
        public bool Disposed;
        public int Reads;

        public byte this[ulong address]
        {
            get { lock (_bytes) return _bytes.TryGetValue(address, out var b) ? b : (byte)0; }
            set { lock (_bytes) _bytes[address] = value; }
        }

        public void Pointer(ulong at, ulong value)
        {
            lock (_bytes) for (int i = 0; i < 8; i++) _bytes[at + (ulong)i] = (byte)(value >> (8 * i));
        }

        public bool Read(ulong address, Span<byte> buffer)
        {
            lock (_bytes)
            {
                Reads++;
                for (int i = 0; i < buffer.Length; i++)
                    if (!_bytes.TryGetValue(address + (ulong)i, out buffer[i])) return false; // memoria sin mapear
                return true;
            }
        }

        public void Dispose() => Disposed = true;

        /// <summary>La disposición de Luigi's Mansion: devuelve dónde quedan motor1, motor2, golpe1 y golpe2.</summary>
        public (ulong Motor1, ulong Motor2, ulong Hit1, ulong Hit2) Luigi()
        {
            Pointer(Base + 0x4F6C98, 0x20000000); Pointer(0x20000000, 0x20001000); Pointer(0x20001000 + 0x18, 0x20002000);
            var at = (0x20002000ul + 0x2C, 0x20002000ul + 0x30, 0x20002000ul + 0x44, 0x20002000ul + 0x48);
            this[at.Item1] = 0; this[at.Item2] = 0; this[at.Item3] = 0; this[at.Item4] = 0;
            return at;
        }

        /// <summary>La de Scarlet Dawn: alguien jugando, jugando1, contador de disparos del jugador 1 y vida del jugador 1.</summary>
        public (ulong Anyone, ulong Playing1, ulong Shots1, ulong Life1) ScarletDawn()
        {
            Pointer(Base + 0x3087750, 0x30000000);
            var at = (Base + 0x3238B58, 0x30000000ul + 0x231, 0x30000000ul + 0x3A0, 0x30000000ul + 0x364);
            this[at.Item1] = 0; this[at.Item2] = 0; this[at.Item3] = 0; this[at.Item4] = 0;
            this[0x30000000ul + 0x232] = 0; this[0x30000000ul + 0x478] = 0; this[0x30000000ul + 0x43C] = 0;
            return at;
        }
    }

    /// <summary>La vibración pedida por el juego: fichas, direcciones y las tres formas de detectar un aviso.</summary>
    private static void Signals()
    {
        Console.WriteLine();
        Console.WriteLine("== Señal de vibración del juego (lectura de memoria simulada) ==");
        var empty = new Ini();
        var known = new[] { "LuigisMansion", "HOTDSD", "DSPS", "AKB48", "DarkEscape4D" };
        var loaded = known.Select(k => GameSignals.FromIni(empty, k)).ToList();
        Check(loaded.All(g => g != null && g.Errors.Count == 0 && g.Count >= 2 && g.ProcessName.Length != 0 && !g.FromUserIni),
            "las cinco fichas incluidas se entienden sin errores (" + string.Join(", ", loaded.Select(g => g == null ? "?" : g.ProcessName + ":" + g.Count)) + ")");
        Check(GameSignals.FromIni(empty, "SilentHill") == null, "un juego sin ficha no tiene señal: seguirá vibrando por botón");

        ulong t = 200000;
        // Luigi's Mansion: motor (nivel) y golpe (nivel, avisa al activarse), tras una cadena de punteros
        var luigi = GameSignals.FromIni(empty, "LuigisMansion")!;
        var memory = new FakeMemory();
        Check(luigi.Attach(memory) && luigi.Attached, "se engancha a la memoria del juego");
        luigi.Sample(t += 10);
        Check(!luigi.Motor(0) && luigi.Total == 0, "con el juego todavía cargando (punteros sin rellenar) no hay señal ni errores");
        var at = memory.Luigi();
        luigi.Sample(t += 10);
        memory[at.Motor1] = 1; luigi.Sample(t += 10);
        bool on = luigi.Motor(0) && !luigi.Motor(1);
        memory[at.Motor1] = 0; memory[at.Motor2] = 7; luigi.Sample(t += 10);
        Check(on && !luigi.Motor(0) && luigi.Motor(1), "motor: activo mientras el byte no sea 0, cada jugador el suyo");
        memory[at.Hit1] = 3; luigi.Sample(t += 10);
        memory[at.Hit1] = 2; luigi.Sample(t += 10);
        memory[at.Hit1] = 0; luigi.Sample(t += 10);
        memory[at.Hit1] = 3; luigi.Sample(t += 10);
        Check(luigi.Hits(0) == 2 && luigi.Hits(1) == 0 && luigi.Shots(0) == 0, "golpe: un aviso cada vez que la señal se activa, no mientras dura (" + luigi.Hits(0) + ")");
        int reads = memory.Reads;
        luigi.Sample(t += 1);
        Check(memory.Reads == reads, "no lee más a menudo de lo necesario (cada 3 ms como mucho)");
        luigi.Sample(t += 10);
        Check(memory.Reads - reads <= 10, "los punteros compartidos se leen una sola vez por pasada (" + (memory.Reads - reads) + " lecturas para 6 señales y el trozo observado)");
        memory.Alive = false; luigi.Sample(t += 1500);
        Check(!luigi.Attached && memory.Disposed && !luigi.Motor(1), "si el juego se cierra, se suelta su memoria y el motor queda apagado");
        Check(luigi.Summary() is { } summary && summary.Contains("motor2 1 veces") && summary.Contains("golpe1 2"), "resumen para el registro: " + luigi.Summary());
        luigi.Dispose();
        Check(!luigi.Attach(new FakeMemory()), "una sesión terminada ya no se engancha a nada");

        // Scarlet Dawn: disparo = sube el contador de disparos, golpe = baja la vida, solo mientras se juega
        var dawn = GameSignals.FromIni(empty, "HOTDSD")!;
        memory = new FakeMemory();
        var sd = memory.ScarletDawn();
        dawn.Attach(memory);
        memory[sd.Shots1] = 6; memory[sd.Life1] = 3; dawn.Sample(t += 10);
        memory[sd.Shots1] = 7; dawn.Sample(t += 10);
        memory[sd.Playing1] = 1; dawn.Sample(t += 10);
        memory[sd.Shots1] = 8; memory[sd.Life1] = 2; dawn.Sample(t += 10);
        Check(dawn.Shots(0) == 0 && dawn.Hits(0) == 0, "sin nadie jugando (jugando = 0, o jugando1 = 0) no cuenta nada");
        memory[sd.Anyone] = 1; dawn.Sample(t += 10);
        memory[sd.Shots1] = 9; dawn.Sample(t += 10);
        memory[sd.Shots1] = 12; dawn.Sample(t += 10);
        memory[sd.Life1] = 1; dawn.Sample(t += 10);
        memory[sd.Life1] = 3; dawn.Sample(t += 10);  // un botiquín: sube
        Check(dawn.Shots(0) == 2 && dawn.Hits(0) == 1 && dawn.Shots(1) == 0, "sube y baja: un disparo cada vez que avanza el contador (" + dawn.Shots(0) + ") y un golpe al perder vida, no al ganarla (" + dawn.Hits(0) + ")");
        memory[sd.Playing1] = 0; dawn.Sample(t += 10);
        memory[sd.Shots1] = 0; memory[sd.Life1] = 0; dawn.Sample(t += 10);
        memory[sd.Playing1] = 1; memory[sd.Shots1] = 1; memory[sd.Life1] = 3; dawn.Sample(t += 10);
        Check(dawn.Shots(0) == 2 && dawn.Hits(0) == 1, "al terminar la partida y empezar otra no se cuelan avisos");
        dawn.Dispose();

        // La ficha solo vale para la versión del ejecutable para la que se hizo
        string exe = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tpwiimote-prueba-" + Environment.ProcessId + ".bin");
        File.WriteAllText(exe, "esto no es Scarlet Dawn");
        var picky = GameSignals.FromIni(Ini.Parse("[Memoria.X]\nproceso = x\nmd5 = 00112233445566778899aabbccddeeff, " +
            Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(exe))) + "\nmotor1 = 100000"), "X")!;
        bool same = picky.Accepts(exe, out _);
        bool other = GameSignals.FromIni(empty, "HOTDSD")!.Accepts(exe, out string seen);
        File.Delete(exe);
        Check(same && !other && seen.Length == 32 && GameSignals.FromIni(empty, "DSPS")!.Accepts(exe, out _) && picky.Accepts(null, out _),
            "md5: la ficha se usa con el ejecutable para el que se hizo y se rechaza con otro; sin md5 en la ficha vale cualquiera");

        // System 357: dos bits por jugador que alternan con cada aviso
        var storm = GameSignals.FromIni(empty, "DSPS")!;
        memory = new FakeMemory();
        storm.Attach(memory);
        memory[0x301348658] = 0x00; storm.Sample(t += 10);
        memory[0x301348658] = 0x80 | 0x10; storm.Sample(t += 10);   // el primer disparo de cada uno parte de 0 y también cuenta
        memory[0x301348658] = 0x40 | 0x10; storm.Sample(t += 10);
        memory[0x301348658] = 0x80 | 0x10; storm.Sample(t += 10);
        memory[0x301348658] = 0x80 | 0x20; storm.Sample(t += 10);
        memory[0x301348658] = 0x00; storm.Sample(t += 10);          // el juego pone los bits a 0: no es un disparo
        Check(storm.Shots(0) == 3 && storm.Shots(1) == 2, "cambia: un aviso por cada alternancia, con la máscara de cada jugador (J1 " + storm.Shots(0) + ", J2 " + storm.Shots(1) + ")");
        var late = GameSignals.FromIni(empty, "DSPS")!;
        late.Attach(memory);
        memory[0x301348658] = 0x80; late.Sample(t += 10);           // enganchado con la partida empezada: el valor que hay no es un disparo
        Check(late.Shots(0) == 0, "cambia: el valor que ya había al engancharse no cuenta como disparo");
        late.Dispose();
        storm.Dispose();

        // Golpes: varias señales en una clave, y vibración seguida mientras dura una señal de nivel
        var zombie = GameSignals.FromIni(empty, "AKB48")!;
        memory = new FakeMemory();
        for (ulong a = 0; a < 0x18; a++) memory[0x300D92248 + a] = 0;
        zombie.Attach(memory);
        zombie.Sample(t += 10);
        memory[0x300D92249] = 0x80 | 0x04; zombie.Sample(t += 10);          // la butaca vibra (y una lámpara encendida, que no cuenta)
        bool seatBoth = zombie.Hits(0) == 1 && zombie.Hits(1) == 1 && zombie.HitHeld(0) && zombie.HitHeld(1);
        zombie.Sample(t += 400);
        bool still = zombie.HitHeld(0);
        zombie.Sample(t += 700);
        bool capped = !zombie.HitHeld(0);
        memory[0x300D92249] = 0x80; zombie.Sample(t += 10);
        memory[0x300D92248] = 0x08; zombie.Sample(t += 10);                 // aire a la cara del jugador 1
        bool airOne = zombie.Hits(0) == 2 && zombie.Hits(1) == 1 && zombie.HitHeld(0) && !zombie.HitHeld(1);
        memory[0x300D92248] = 0x00; zombie.Sample(t += 10);
        Check(seatBoth && still && capped && airOne && !zombie.HitHeld(0),
            "golpe: la butaca avisa a los dos jugadores y el aire solo al suyo; vibra seguido mientras dura la señal, un segundo como mucho");
        string seen2 = zombie.Observed() ?? "";
        Check(seen2.Contains("+00 b3x2") && seen2.Contains("+01 b7x1 b2x2") && !seen2.Contains("+02"),
            "observa: deja en el registro qué bits han cambiado y cuántas veces (" + seen2 + ")");
        Check((zombie.Summary() ?? "").Contains("golpe1(2) 1"), "resumen con varias señales por clave: " + zombie.Summary());
        zombie.Dispose();

        // Luigi's Mansion: también es un golpe perder vida
        var hurt = GameSignals.FromIni(empty, "LuigisMansion")!;
        memory = new FakeMemory();
        memory.Luigi();
        hurt.Attach(memory);
        hurt.Sample(t += 10);
        memory.Pointer(memory.Base + 0x4FB0C0, 0x21000000); memory.Pointer(0x21000000 + 0x48, 0x21001000);
        memory[0x21001000 + 0x550] = 5; hurt.Sample(t += 10);                // empieza la partida: no es un golpe
        memory[0x21001000 + 0x550] = 4; hurt.Sample(t += 10);
        Check(hurt.Hits(0) == 1 && hurt.Hits(1) == 0 && !hurt.HitHeld(0), "Luigi's Mansion: perder vida es un golpe, y empezar la partida no (" + hurt.Hits(0) + ")");
        Check(hurt.Observed() == "no se ha podido leer", "observa: si el trozo de memoria no se puede leer, se dice");
        hurt.Dispose();
        var sloppy = GameSignals.FromIni(Ini.Parse("[Memoria.X]\nproceso = x\nobserva = 100000\ngolpe1 = 100000, zz"), "X")!;
        Check(sloppy.Errors.Count == 2 && sloppy.Count == 1, "observa sin tamaño y una señal mal escrita de una lista se avisan (" + sloppy.Errors.Count + " errores, " + sloppy.Count + " señal)");

        // Fichas escritas por el usuario
        var ini = Ini.Parse("[Memoria.DSPS]\nproceso = otro.exe\nmotor3 = 0x1000 + 20 - 8 & 0F\n[Memoria.Raro]\nproceso = x\nmotor1 = [base+10\ndisparo9 = 100\ncosa1 = 100\ngolpe2 = baja zz\nmotor2 = cambia 500000 & 3\n" +
                            "[Memoria.SinProceso]\nmotor1 = 100000");
        var own = GameSignals.FromIni(ini, "DSPS")!;
        memory = new FakeMemory();
        own.Attach(memory);
        memory[0x1018] = 0xF0; own.Sample(t += 10);
        bool masked = !own.Motor(2);
        memory[0x1018] = 0xF1; own.Sample(t += 10);
        Check(own.FromUserIni && own.ProcessName == "otro.exe" && own.Count == 1 && masked && !own.Motor(2),
            "la ficha del ini manda sobre la incluida; una dirección por debajo de 64 KB se ignora");
        own.Dispose();
        var odd = GameSignals.FromIni(ini, "Raro")!;
        Check(odd.Errors.Count == 4 && odd.Count == 1, "las líneas mal escritas se señalan una a una y las buenas siguen valiendo (" + odd.Errors.Count + " avisos)");
        foreach (var error in odd.Errors) Console.WriteLine("        | " + error);
        memory = new FakeMemory();
        odd.Attach(memory);
        memory[0x500000] = 1; odd.Sample(t += 10);
        memory[0x500000] = 2; odd.Sample(t += 10);
        Check(!odd.Motor(1) && odd.Shots(1) == 1, "un motor con una señal que alterna se trata como disparos");
        odd.Dispose();
        var bad = GameSignals.FromIni(ini, "SinProceso")!;
        Check(bad.Count == 0 && bad.Errors.Count == 1, "una ficha sin \"proceso\" no se usa");

        var rules = RumbleRules.FromIni(Ini.Parse("[Vibracion]\nmodo = rafaga\n[Vibracion.A]\norigen = boton\n[Vibracion.B]\norigen = ambos\ngolpe_ms = 300\n[Vibracion.C]\norigen = juego"), "A", 0);
        var both = RumbleRules.FromIni(Ini.Parse("[Vibracion]\nmodo = rafaga\n[Vibracion.B]\norigen = ambos\ngolpe_ms = 300"), "B", 0);
        var auto = RumbleRules.FromIni(Ini.Parse("[Vibracion]\nmodo = rafaga"), "C", 0);
        Check(rules.Source == RumbleRules.Origin.Button && both.Source == RumbleRules.Origin.Both && both.HitMs == 300 &&
              auto.Source == RumbleRules.Origin.Auto && auto.HitMs == 150, "[Vibracion] origen = boton / ambos / juego y golpe_ms");

        // La memoria de un proceso de verdad: este mismo
        using var self = ProcessMemory.Find(System.Diagnostics.Process.GetCurrentProcess().ProcessName);
        var header = new byte[2];
        Check(self != null && self.Alive && self.Base != 0 && self.Read(self.Base, header) && header[0] == (byte)'M' && header[1] == (byte)'Z' &&
              !self.Read(0x10, header), "lectura real de la memoria de un proceso (el de las pruebas): cabecera del ejecutable en \"base\"");
        Check(ProcessMemory.Find("no-existe-este-proceso-" + Environment.ProcessId) == null, "un proceso que no existe no se encuentra");
    }

    /// <summary>El escalado por Windows de los juegos de tamaño fijo, contra una clave de registro de prueba.</summary>
    private static void Scaling(string work)
    {
        Console.WriteLine();
        Console.WriteLine("ESCALADO POR WINDOWS (clave de registro de prueba)");
        string layers = @"Software\TPWiimotePruebas\Layers" + Environment.ProcessId;
        string tp = Path.Combine(work, "tp falso");
        Directory.CreateDirectory(Path.Combine(tp, "UserProfiles"));
        string game = Path.Combine(tp, "Roms", "Luigi & Co", "VACUUM.exe");
        string other = Path.Combine(tp, "Roms", "Otro", "juego.exe");
        string loader = Path.Combine(tp, "cores", "TeknoParrot", "BudgieLoader.exe");
        string outside = @"C:\Otra carpeta\programa.exe";
        File.WriteAllText(Path.Combine(tp, "UserProfiles", "LuigisMansion.xml"),
            "<GameProfile>\n  <ProfileName>LuigisMansion</ProfileName>\n  <GamePath>" + game.Replace("&", "&amp;") + "</GamePath>\n</GameProfile>");
        File.WriteAllText(Path.Combine(tp, "UserProfiles", "Otro.xml"), "<GameProfile><GamePath>" + other + "</GamePath></GameProfile>");
        string iniText = "[Pantalla.LuigisMansion]\nescalado = windows\n[Pantalla.Otro]\nescalado = juego\n";
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(layers, false);
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(layers, true)!;
            string Value(string name) => key.GetValue(name) as string ?? "(no está)";
            void Launch(string gamePath)   // lo que escribe TeknoParrot al lanzar un juego: el juego y, después, el cargador
            {
                key.SetValue(gamePath, "~ HIGHDPIAWARE");
                key.SetValue(loader, "HIGHDPIAWARE ~");
            }
            key.SetValue(outside, "~ HIGHDPIAWARE");

            Check(ScalingGuard.Profiles(Ini.Parse(Config.DefaultText)).SequenceEqual(new[] { "LuigisMansion" }), "el ini por defecto pide el escalado por Windows solo para LuigisMansion");
            var guard = new ScalingGuard(() => Ini.Parse(iniText), tp, layers);
            Check(guard.GamePath("LuigisMansion") == game, "la ruta del juego sale del perfil del usuario (con sus caracteres especiales)");

            // Al abrir TeknoParrot: se prepara el juego, pero el cargador (común a todos) no se toca
            Launch(game);
            int n = guard.Apply(launching: false);
            Check(n == 1 && Value(game) == "~ DPIUNAWARE" && Value(loader) == "HIGHDPIAWARE ~", "al abrir TeknoParrot se prepara el juego y no se toca el cargador (" + Value(game) + " / " + Value(loader) + ")");

            // Lanzamiento del juego: las dos marcas quedan en \"que escale Windows\"
            Launch(game);
            n = guard.Apply();
            Check(n == 2 && Value(game) == "~ DPIUNAWARE" && Value(loader) == "~ DPIUNAWARE", "al lanzar el juego se corrigen su marca y la del cargador (" + Value(game) + " / " + Value(loader) + ")");
            Check(guard.Apply() == 0, "si ya está bien no se vuelve a escribir");
            Check(Value(outside) == "~ HIGHDPIAWARE", "no se toca ningún otro programa");

            // Otras capas de compatibilidad que hubiese puesto el usuario se conservan
            key.SetValue(game, "~ HIGHDPIAWARE WIN8RTM");
            guard.Apply();
            Check(Value(game) == "~ DPIUNAWARE WIN8RTM", "se conservan otros ajustes de compatibilidad del juego (" + Value(game) + ")");

            // Pasados los segundos del arranque, otro juego se lanza como quiere TeknoParrot
            Thread.Sleep(3200);
            Launch(other);
            n = guard.Apply();
            Check(n == 0 && Value(other) == "~ HIGHDPIAWARE" && Value(loader) == "HIGHDPIAWARE ~", "los demás juegos se lanzan como siempre (" + Value(other) + " / " + Value(loader) + ")");

            // Con la vigilancia en marcha: se corrige solo, y enseguida
            guard.Start();
            Thread.Sleep(300);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Launch(game);
            bool done = false;   // sin dormir entre miradas, para medir de verdad lo que tarda
            while (!done && clock.ElapsedMilliseconds < 2000) done = Value(game) == "~ DPIUNAWARE" && Value(loader) == "~ DPIUNAWARE";
            double ms = clock.Elapsed.TotalMilliseconds;
            Check(done, "la vigilancia corrige las dos marcas sola al lanzar el juego");
            Console.WriteLine("      tiempo hasta dejarlas corregidas: " + ms.ToString("0.0", CultureInfo.InvariantCulture) + " ms");
            Check(ms < 20, "y lo hace en menos de 20 ms");
            guard.Stop();
            Check(ScalingGuard.Inspect(0) == null, "sin ventana de juego no se inventa nada");
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(layers, false);
            try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(@"Software\TPWiimotePruebas", false); } catch { }
        }
    }

    /// <summary>
    /// El enganche al lanzamiento, con el GameWindowTracker de verdad: TeknoParrot escribe las marcas y, antes
    /// de lanzar el cargador, apunta su nombre; al volver de esa llamada las marcas tienen que estar corregidas.
    /// </summary>
    private static void ScalingHook(System.Reflection.Assembly common, string tp)
    {
        const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        string layers = @"Software\TPWiimotePruebas\Gancho" + Environment.ProcessId;
        var tracker = common.GetType("TeknoParrotUi.Common.InputListening.GameWindowTracker")!;
        var names = (HashSet<string>)tracker.GetField("ProcessNames", any)!.GetValue(null)!;
        void Reset() => tracker.GetMethod("Reset", any)!.Invoke(null, null);
        void Add(string path) => tracker.GetMethod("AddExecutable", any)!.Invoke(null, new object[] { path });
        string loader = Path.Combine(tp, "cores", "TeknoParrot", "BudgieLoader.exe");
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(layers, false);
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(layers, true)!;
            string Value(string name) => key.GetValue(name) as string ?? "(no está)";
            var guard = new ScalingGuard(() => Ini.Parse("[Pantalla.LuigisMansion]\nescalado = windows\n"), tp, layers);
            string? game = guard.GamePath("LuigisMansion");
            if (game == null) { Console.WriteLine("      (sin perfil LuigisMansion: no se prueba el enganche)"); return; }
            guard.Refresh();
            Add(@"C:\algo\Previo.exe");
            Check(guard.HookLaunch(common) && guard.HookLaunch(common), "el enganche al lanzamiento de juegos entra en esta versión de TeknoParrot y de .NET");
            Check(names.Contains("previo") && names.Count == 1, "el conjunto de TeknoParrot conserva lo que tenía y sigue sin distinguir mayúsculas");

            // Lo que hace TeknoParrot al lanzar, en su orden
            Reset(); Add(game);
            key.SetValue(game, "~ HIGHDPIAWARE");
            key.SetValue(loader, "~ HIGHDPIAWARE");
            Add(loader);
            string g = Value(game), l = Value(loader);   // sin esperar nada: tiene que estar hecho ya
            Check(g == "~ DPIUNAWARE" && l == "~ DPIUNAWARE", "al apuntar TeknoParrot el cargador, las dos marcas quedan corregidas en el acto (" + g + " / " + l + ")");
            Check(names.Contains("VACUUM") && names.Contains("budgieloader") && names.Count == 2, "y TeknoParrot sigue reconociendo los procesos del juego");
            int taps = guard.Taps;
            for (int i = 0; i < 200; i++) names.Contains("VACUUM");
            Check(guard.Taps - taps <= 1, "las consultas repetidas del oyente no repiten el trabajo");
            Reset();
            Check(names.Count == 0, "al terminar el juego el conjunto se vacía como siempre");
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(layers, false);
            try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(@"Software\TPWiimotePruebas", false); } catch { }
        }
    }

    // ---------------------------------------------------------------------------------------------

    private static bool Camera(PointerTracker tracker, AimModel model, bool accel, out float x, out float y, int hide = -1)
    {
        model.Compute(out var dots, out var gx, out var gy, out var gz);
        var ir = new IrDot[4];
        for (int i = 0; i < 2; i++) ir[i] = new IrDot { X = dots[i].X, Y = dots[i].Y, Size = 3, Visible = dots[i].Visible && i != hide };
        // Varios informes por postura, como en la realidad (llegan 200 por segundo): el giro se promedia.
        bool seen = false;
        x = y = 0;
        for (int i = 0; i < 40; i++)
            seen = accel ? tracker.Update(ir, (float)gx, (float)gy, (float)gz, out x, out y) : tracker.Update(ir, 0, 0, 0, out x, out y);
        return seen;
    }

    private static PointerWindow Calibrate(Func<double, double, (float X, float Y)> shoot, bool fourCorners)
    {
        var tl = shoot(0, 0); var tr = shoot(1, 0); var br = shoot(1, 1); var bl = shoot(0, 1);
        return fourCorners
            ? PointerWindow.Quad(new[] { tl.X, tr.X, br.X, bl.X }, new[] { tl.Y, tr.Y, br.Y, bl.Y })
            : PointerWindow.Rect(tl.X, tl.Y, br.X, br.Y);
    }

    private static void Geometry()
    {
        Console.WriteLine("== Puntero: del modelo físico (pantalla + barra + cámara) a coordenadas de pantalla ==");
        var model = new AimModel();
        var tracker = new PointerTracker();
        (float X, float Y) Shoot(double u, double v)
        {
            model.U = u; model.V = v; model.RollDeg = 0;
            Camera(tracker, model, true, out var x, out var y);
            return (x, y);
        }
        var window = Calibrate(Shoot, true);
        var rect = Calibrate(Shoot, false);
        Console.WriteLine("   calibración simulada (4 esquinas): " + Config.FormatWindow(window));
        Check(window.Valid && window.X[1] > window.X[0] && window.Y[3] > window.Y[0], "apuntar a la derecha y abajo aumenta X e Y (ejes sin invertir)");
        Check(Config.ParseWindow(Config.FormatWindow(window)) is { Valid: true, IsRect: false } && Config.ParseWindow(Config.FormatWindow(rect)) is { IsRect: true },
            "la calibración se escribe y se lee del ini en los dos formatos");

        double worst = 0, worstRect = 0, center = 0;
        foreach (double u in new[] { 0.05, 0.25, 0.5, 0.75, 0.95 })
            foreach (double v in new[] { 0.05, 0.25, 0.5, 0.75, 0.95 })
            {
                var (cx, cy) = Shoot(u, v);
                window.Map(cx, cy, out var px, out var py);
                rect.Map(cx, cy, out var rx, out var ry);
                double error = Math.Max(Math.Abs(px - u), Math.Abs(py - v));
                worst = Math.Max(worst, error);
                worstRect = Math.Max(worstRect, Math.Max(Math.Abs(rx - u), Math.Abs(ry - v)));
                if (u == 0.5 && v == 0.5) center = error;
            }
        // El modelo en sí, sin el redondeo a píxeles enteros de la cámara: varias posturas y posiciones del jugador
        double exact = 0;
        foreach (var (distance, ex, ey, barBelow) in new[] { (2.2, 0.0, 0.0, false), (1.8, 0.0, 0.0, false), (3.5, 0.0, 0.0, false), (2.2, 0.7, 0.0, false), (2.4, -0.4, -0.2, false), (2.2, 0.0, 0.45, false), (2.2, 0.3, 0.0, true) })
        {
            var ideal = new AimModel { Distance = distance, EyeX = ex, EyeY = ey };
            if (barBelow) ideal.BarOffset = -(ideal.ScreenHeight + 0.06);
            (float X, float Y) At(double u, double v, double roll = 0) { ideal.U = u; ideal.V = v; ideal.RollDeg = roll; return ideal.Ideal(); }
            var w = Calibrate((u, v) => At(u, v), true);
            foreach (double u in new[] { 0.02, 0.3, 0.5, 0.7, 0.98 })
                foreach (double v in new[] { 0.02, 0.3, 0.5, 0.7, 0.98 })
                    foreach (double roll in new[] { 0.0, 40, -75 })
                    {
                        var (cx, cy) = At(u, v, roll);
                        w.Map(cx, cy, out var px, out var py);
                        exact = Math.Max(exact, Math.Max(Math.Abs(px - u), Math.Abs(py - v)));
                    }
        }
        Check(exact < 0.004, "modelo geométrico (sin redondeo a píxeles), 7 posiciones del jugador x 25 puntos x 3 giros: error máx. " + F(exact * 100) + " %");
        Check(worst < 0.015, "con los píxeles enteros de la cámara real, rejilla 5x5: " + F(worst * 100) + " % de la pantalla (en el centro " + F(center * 100) + " %; con solo 2 esquinas serían " + F(worstRect * 100) + " %)");

        // Otras posiciones del jugador: más cerca, más lejos, desplazado a un lado, sentado más bajo
        foreach (var (distance, ex, ey, label) in new[] { (1.7, 0.0, 0.0, "a 1,7 m"), (3.5, 0.0, 0.0, "a 3,5 m"), (2.2, 0.7, 0.0, "70 cm a la derecha"), (2.4, -0.4, -0.2, "a la izquierda y más bajo") })
        {
            var other = new AimModel { Distance = distance, EyeX = ex, EyeY = ey };
            var t = new PointerTracker();
            (float X, float Y) ShootOther(double u, double v)
            {
                other.U = u; other.V = v;
                bool seen = Camera(t, other, true, out var x, out var y);
                other.Compute(out var dots, out _, out _, out _);
                if (!seen || !dots[0].Visible || !dots[1].Visible) throw new InvalidOperationException("barra fuera del campo de la cámara");
                return (x, y);
            }
            try
            {
                var w = Calibrate(ShootOther, true);
                double e = 0;
                foreach (double u in new[] { 0.1, 0.5, 0.9 })
                    foreach (double v in new[] { 0.1, 0.5, 0.9 })
                    {
                        var (cx, cy) = ShootOther(u, v);
                        w.Map(cx, cy, out var px, out var py);
                        e = Math.Max(e, Math.Max(Math.Abs(px - u), Math.Abs(py - v)));
                    }
                Check(e < 0.015, "jugador " + label + ": error máx. " + F(e * 100) + " %");
            }
            catch (InvalidOperationException ex2) { Console.WriteLine("   (jugador " + label + ": " + ex2.Message + " en alguna esquina; no se puede calibrar ahí, igual que con una Wii)"); }
        }

        worst = 0;
        int samples = 0;
        foreach (double roll in new[] { -170.0, -120, -90, -45, -15, 15, 45, 90, 120, 170, 180 })
            foreach (double u in new[] { 0.2, 0.5, 0.8 })
                foreach (double v in new[] { 0.2, 0.5, 0.8 })
                {
                    var fresh = new PointerTracker(); // sin historia: solo el acelerómetro deshace la ambigüedad de 180 grados
                    model.U = u; model.V = v; model.RollDeg = roll;
                    model.Compute(out var dots, out _, out _, out _);
                    if (!dots[0].Visible || !dots[1].Visible) continue; // un LED fuera del campo de la cámara
                    Camera(fresh, model, true, out var cx, out var cy);
                    window.Map(cx, cy, out var px, out var py);
                    worst = Math.Max(worst, Math.Max(Math.Abs(px - u), Math.Abs(py - v)));
                    samples++;
                }
        Check(worst < 0.015 && samples > 80, "con el mando girado de -170 a 180 grados el puntero no se mueve (error máx. " + F(worst * 100) + " % en " + samples + " posturas)");

        // Sin acelerómetro fiable (mando en movimiento): el giro se sigue por continuidad.
        var moving = new PointerTracker();
        worst = 0;
        model.U = 0.3; model.V = 0.6;
        for (double roll = 0; roll <= 175; roll += 5)
        {
            model.RollDeg = roll;
            Camera(moving, model, roll == 0, out var cx, out var cy);
            window.Map(cx, cy, out var px, out var py);
            worst = Math.Max(worst, Math.Max(Math.Abs(px - 0.3), Math.Abs(py - 0.6)));
        }
        Check(worst < 0.015, "girando poco a poco sin acelerómetro el puntero tampoco salta (error máx. " + F(worst * 100) + " %)");

        // Un punto tapado: se mantiene la posición con el otro.
        var single = new PointerTracker();
        model.RollDeg = 20; model.U = 0.4; model.V = 0.4;
        Camera(single, model, true, out _, out _);
        model.U = 0.45;
        Camera(single, model, true, out var gx2, out var gy2, hide: 1);
        Camera(new PointerTracker(), model, true, out var ex3, out var ey3);
        Check(Math.Abs(gx2 - ex3) < 3 && Math.Abs(gy2 - ey3) < 3, "con un solo punto visible sigue el movimiento (desvío " + F(Math.Abs(gx2 - ex3)) + ", " + F(Math.Abs(gy2 - ey3)) + " px de cámara)");

        // Informativo: qué da la ventana por defecto con esta geometría (tele de 46 pulgadas a 2,2 m, barra encima)
        var standard = PointerWindow.Default(true);
        model.RollDeg = 0;
        foreach (var (u, v, name) in new[] { (0.5, 0.5, "centro"), (0.0, 0.0, "esquina sup. izq."), (1.0, 1.0, "esquina inf. der.") })
        {
            var (cx, cy) = Shoot(u, v);
            standard.Map(cx, cy, out var px, out var py);
            Console.WriteLine("   sin calibrar, apuntando a " + name + " -> X " + F(px) + "  Y " + F(py));
        }
    }

    // ---------------------------------------------------------------------------------------------

    private static void Files()
    {
        Console.WriteLine();
        Console.WriteLine("== Formatos de fichero ==");
        BtAddr.TryParse("00:19:1d:aa:bb:cc", out var host);
        BtAddr.TryParse("00:1f:32:11:22:33", out var remote);
        Check(host.ToString() == "00:19:1d:aa:bb:cc" && host[5] == 0x00 && host[0] == 0xcc, "direcciones Bluetooth: texto <-> orden HCI");
        var key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var encoded = Bonds.Encode(host, new List<Bond> { new() { Address = remote, Name = "Nintendo RVL-CNT-01-TR", Key = key } });
        var decoded = encoded == null ? null : Bonds.Decode(encoded, host);
        Check(decoded is { Count: 1 } && decoded[0].Address == remote && decoded[0].Name.EndsWith("-TR") && decoded[0].Key.SequenceEqual(key), "emparejamientos: codificar y descodificar");
        Check(Bonds.FileName("usb-bluetooth-bonds-", host).Length == "usb-bluetooth-bonds-".Length + 20, "nombre de fichero por adaptador (" + Bonds.FileName("usb-bluetooth-bonds-", host) + ")");

        var rules = ButtonRules.FromIni(Ini.Parse(Config.DefaultText), "HOTD4ELF2");
        var names = new[] { "Player 1 Gun Trigger", "Player 1 Reload", "Player 1 Grenade", "Player 2 Gun Trigger", "Player 2 Reload", "Player 2 Grenade", "Coin 1", "Coin 2", "Player 1 Start", "Player 2 Start" };
        Check(rules.Resolve(VButton.B, 2, names).SequenceEqual(new[] { "Player 2 Gun Trigger" }) &&
              rules.Resolve(VButton.A, 1, names).SequenceEqual(new[] { "Player 1 Grenade" }) &&
              rules.Resolve(VButton.Minus, 2, names).SequenceEqual(new[] { "Coin 2" }) &&
              rules.Resolve(VButton.OffscreenShot, 1, names).SequenceEqual(new[] { "Player 1 Reload" }) &&
              rules.Resolve(VButton.Home, 1, names).Count == 0, "reglas de botones: alternativas, {n} y ajustes por juego");
    }

    // ---------------------------------------------------------------------------------------------

    private static string Diagnose(FakeAdapter adapter, FakeWiimote remote, BtHost host) =>
        "mando " + remote.Address + ": conectado=" + remote.Connected + " autenticado=" + remote.Authenticated + " canales=" + remote.ChannelsOpen + " emite=" + remote.Streaming +
        " traza=[" + string.Join("; ", remote.Trace) + "] l2cap=[" + string.Join(" ", remote.Signals) + "] comandos=" + string.Join(" ", adapter.Commands.Skip(Math.Max(0, adapter.Commands.Count - 30)).Select(c => c.ToString("x4"))) +
        " estado=" + host.Status;

    private static void Aim(FakeWiimote remote, double u, double v, double roll = 0) { remote.Aim.U = u; remote.Aim.V = v; remote.Aim.RollDeg = roll; }

    private static void EndToEnd(string work, string? tp)
    {
        Console.WriteLine();
        Console.WriteLine("== De extremo a extremo: mando simulado -> HCI -> L2CAP -> HID -> puntero -> puente -> TeknoParrot ==");
        var adapter = new FakeAdapter("00:19:1d:aa:bb:cc");
        var knownKey = Enumerable.Range(0x20, 16).Select(i => (byte)i).ToArray();
        var first = new FakeWiimote("00:1f:32:11:11:11", knownKey);
        var second = new FakeWiimote("00:1f:c5:22:22:22") { Name = "Nintendo RVL-CNT-01-TR" };
        adapter.Add(first); adapter.Add(second);

        // El primer mando ya está emparejado "en Cemu": su clave solo existe en un fichero con el formato de Cemu.
        string cemu = Path.Combine(work, "cemu", "controllerProfiles");
        Directory.CreateDirectory(cemu);
        Bonds.Save(Path.Combine(cemu, Bonds.FileName("usb-bluetooth-bonds-", adapter.Local)), adapter.Local,
            new List<Bond> { new() { Address = first.Address, Name = first.Name, Key = knownKey } });

        string dir = Path.Combine(work, "wiimote");
        Directory.CreateDirectory(dir);
        var config = Config.Load(dir);
        Ini.SetValue(config.IniPath, "General", "cemu", Path.Combine(work, "cemu"));
        Ini.SetValue(config.IniPath, "General", "vibracion_disparo_ms", "80");
        Ini.SetValue(config.IniPath, "Puntero", "suavizado", "1");
        config.Reload();
        Check(config.Host.CemuDirs.Contains(cemu) && config.RumbleMs == 80, "TPWiimote.ini: se crea solo, se edita conservando el resto y se relee");

        var host = new BtHost(config.Host) { TransportOverride = () => adapter.Reopen() };
        var manager = new WiimoteManager(host, config.Wii);
        var bridge = new TpBridge(config, host, manager);
        host.Start();

        Check(WaitFor(() => host.Status.StartsWith("Adaptador listo", StringComparison.Ordinal), 3000), "el adaptador se inicia (reset, versión, búferes, dirección, filtros)");
        Check(Logged("emparejamientos tomados de Cemu: 1 nuevos"), "lee el emparejamiento guardado por Cemu");

        first.PressToReconnect();
        Check(WaitFor(() => manager.Snapshot().Count == 1 && manager.Snapshot()[0].HasData, 4000), "mando ya emparejado: se reconecta con un botón y empieza a mandar datos");
        if (manager.Snapshot().Count != 1) Console.WriteLine("   [diag] " + Diagnose(adapter, first, host));
        var one = manager.Snapshot().FirstOrDefault();
        if (one == null) { host.Stop(); return; }
        Check(one.Seat == 0 && first.Leds == 0x10, "es el jugador 1 y se le enciende el LED 1");
        Check(first.IrEnabled1 && first.IrEnabled2 && first.Mode == 0x33 && first.RegisterWrites == 5, "cámara infrarroja configurada (5 registros) y modo de informes 0x33");
        Check(WaitFor(() => host.LinkSummary.Contains("sniff 5 ms", StringComparison.Ordinal), 6000), "enlace en modo sniff de 5 ms, como en la consola (" + host.LinkSummary + ")");

        // Calibración como la hace TPWiimote.exe: cuatro esquinas
        var cornersX = new float[4]; var cornersY = new float[4];
        var corners = new[] { (0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0) };
        for (int i = 0; i < 4; i++)
        {
            Aim(first, corners[i].Item1, corners[i].Item2); Thread.Sleep(250);
            cornersX[i] = one.CameraX; cornersY[i] = one.CameraY;
        }
        var window = PointerWindow.Quad(cornersX, cornersY);
        Ini.SetValue(config.IniPath, "Puntero", "ventana", Config.FormatWindow(window));
        config.Reload();
        Check(config.Wii.Window is { Valid: true }, "calibración guardada en el ini: " + Config.FormatWindow(window));
        double worst = 0;
        foreach (var (u, v, roll) in new[] { (0.5, 0.5, 0.0), (0.2, 0.8, 0.0), (0.8, 0.2, 35.0), (0.35, 0.4, -80.0) })
        {
            Aim(first, u, v, roll); Thread.Sleep(300);
            worst = Math.Max(worst, Math.Max(Math.Abs(one.PointerX - u), Math.Abs(one.PointerY - v)));
        }
        Check(worst < 0.015 && !one.Offscreen, "puntero del mando 1 por toda la cadena (error máx. " + F(worst * 100) + " %)");
        Aim(first, 1.3, 0.5); Thread.Sleep(300);
        Check(one.Offscreen, "apuntar fuera de la pantalla (barra aún visible) se detecta");
        first.BarHidden = true; Thread.Sleep(350);
        Check(one.Offscreen && !one.CameraVisible, "perder de vista la barra también cuenta como fuera de pantalla");
        first.BarHidden = false; Aim(first, 0.5, 0.5); Thread.Sleep(300);
        Check(!one.Offscreen && Math.Abs(one.PointerX - 0.5) < 0.03, "y al volver a apuntar a la pantalla se recupera");

        // Mando nuevo con el botón SYNC
        second.Discoverable = true;
        host.RequestSync();
        Check(WaitFor(() => manager.Snapshot().Count == 2 && manager.Snapshot()[1].HasData, 8000), "mando nuevo: se empareja con SYNC (búsqueda, nombre, PIN, clave) y manda datos");
        second.Discoverable = false;
        var two = manager.Snapshot().FirstOrDefault(w => w.Address == second.Address);
        Check(two is { Seat: 1 } && second.Leds == 0x20 && second.LinkKey != null, "es el jugador 2, LED 2, con clave nueva");
        string ownBonds = Path.Combine(dir, Bonds.FileName("emparejamientos-", adapter.Local));
        Check(WaitFor(() => Bonds.Load(ownBonds, adapter.Local) is { Count: 2 }, 2000), "los dos emparejamientos quedan guardados en el fichero propio");
        Check(Bonds.Load(Path.Combine(cemu, Bonds.FileName("usb-bluetooth-bonds-", adapter.Local)), adapter.Local) is { Count: 1 }, "el fichero de Cemu no se ha tocado");

        one.Rumble(120);
        Check(WaitFor(() => first.Rumble, 300) && WaitFor(() => !first.Rumble, 600), "la vibración se enciende y se apaga sola");
        Thread.Sleep(100);
        int startsBefore = first.RumbleStarts;
        one.RumblePattern(40, 60, 450);
        Thread.Sleep(900);
        int bursts = first.RumbleStarts - startsBefore;
        Check(bursts >= 3 && bursts <= 6 && !first.Rumble, "vibración a ráfagas: " + bursts + " pulsos en 450 ms (40 ms sí, 60 ms no) y se apaga sola si nadie la renueva");

        if (tp != null) WithTeknoParrot(work, tp, bridge, first, second, one, two);

        // Apagar un mando, perder el adaptador, cerrar
        adapter.PowerOff(second);
        Check(WaitFor(() => manager.Snapshot().Count == 1, 2000), "apagar un mando lo quita de la lista");
        int opens = adapter.Opens;
        adapter.Broken = true;
        Check(WaitFor(() => adapter.Opens > opens && host.Status.StartsWith("Adaptador listo", StringComparison.Ordinal), 6000), "si el adaptador falla, se reabre solo");
        first.PressToReconnect(); second.PressToReconnect();
        Check(WaitFor(() => manager.Snapshot().Count == 2 && manager.Snapshot().All(w => w.HasData), 5000), "y los dos mandos vuelven con un botón, ya sin emparejar de nuevo");
        if (manager.Snapshot().Count != 2) Console.WriteLine("   [diag] " + Diagnose(adapter, first, host) + "\n   [diag] " + Diagnose(adapter, second, host));
        Check(manager.Snapshot().First(w => w.Address == first.Address).Seat == 0, "el primero en reconectar vuelve a ser el jugador 1");
        host.Stop();
        Check(!first.Connected && !second.Connected, "al cerrar se desconectan los mandos (se apagan en vez de quedarse encendidos)");
        Check(first.Trace.Count == 0 && second.Trace.Count == 0, "los mandos simulados no han recibido nada inesperado" + (first.Trace.Count + second.Trace.Count == 0 ? "" : ": " + string.Join("; ", first.Trace.Concat(second.Trace).Take(5))));
    }

    // ---------------------------------------------------------------------------------------------

    private static void WithTeknoParrot(string work, string tp, TpBridge bridge, FakeWiimote first, FakeWiimote second, Wiimote one, Wiimote? two)
    {
        Console.WriteLine();
        Console.WriteLine("== Con la TeknoParrotUi.Common.dll real (sin abrir TeknoParrot) ==");
        // Copia de los perfiles del usuario: TeknoParrot no se toca.
        string copy = Path.Combine(work, "tp");
        Directory.CreateDirectory(Path.Combine(copy, "UserProfiles"));
        foreach (var file in Directory.GetFiles(Path.Combine(tp, "UserProfiles"), "*.xml"))
            File.Copy(file, Path.Combine(copy, "UserProfiles", Path.GetFileName(file)), true);
        Environment.CurrentDirectory = copy;

        var harness = new TpHarness(tp);
        // La memoria de los juegos, simulada: nunca se abre un proceso de verdad desde las pruebas del puente
        FakeMemory? game = null;
        bridge.OpenGame = _ => game;
        bridge.AwakeMs = 900;
        Check(bridge.Resolve(harness.Common), "la versión instalada (" + harness.Common.GetName().Version + ") tiene todo lo que usa el puente");
        ScalingHook(harness.Common, copy);

        bool firstProfile = true;
        foreach (var xml in Directory.GetFiles(Path.Combine(copy, "UserProfiles"), "*.xml").OrderBy(f => f))
        {
            string name = Path.GetFileNameWithoutExtension(xml);
            Console.WriteLine();
            Console.WriteLine("   -- " + name + " --");
            object profile;
            try { profile = harness.LoadProfile(xml); }
            catch (Exception ex) { Check(false, name + ": TeknoParrot no pudo leer el perfil: " + (ex.InnerException ?? ex).Message); continue; }
            if (string.IsNullOrEmpty(TpHarness.Get<string>(profile, "ProfileName"))) profile.GetType().GetProperty("ProfileName")!.SetValue(profile, name);

            first.Buttons = 0; second.Buttons = 0;
            Aim(first, 0.5, 0.5); Aim(second, 0.5, 0.5);
            Thread.Sleep(150);
            game = null;
            bridge.QuietPresses = 60;
            harness.StartSession(profile);
            if (!WaitFor(() => bridge.SessionActive && bridge.ProfileName == TpHarness.Get<string>(profile, "ProfileName"), 2000))
            {
                Check(false, name + ": el puente no detectó la sesión");
                continue;
            }
            Check(true, name + ": sesión detectada");

            int xMin = TpHarness.Get<short>(profile, "xAxisMin"), xMax = TpHarness.Get<short>(profile, "xAxisMax");
            int yMin = TpHarness.Get<short>(profile, "yAxisMin"), yMax = TpHarness.Get<short>(profile, "yAxisMax");
            bool simple = TpHarness.Get<bool>(profile, "InvertedMouseAxis") && !TpHarness.Get<bool>(profile, "Use16BitAnalog") && !TpHarness.Get<bool>(profile, "HighResolutionAxis");
            bool swapped = name is "LuigisMansion";

            // Puntería de los dos jugadores a la vez, en puntos distintos
            Aim(first, 0.25, 0.70); Aim(second, 0.80, 0.10);
            Thread.Sleep(350);
            var a = (byte[])harness.AnalogBytes.Clone();
            Aim(first, 0.75, 0.30); Aim(second, 0.20, 0.90);
            Thread.Sleep(350);
            var b = (byte[])harness.AnalogBytes.Clone();
            Console.WriteLine("      ejes X " + xMin + ".." + xMax + ", Y " + yMin + ".." + yMax + (simple ? "" : " (formato especial)") +
                "; AnalogBytes: " + Convert.ToHexString(a, 0, 8) + " -> " + Convert.ToHexString(b, 0, 8));
            if (simple)
            {
                int ix = swapped ? 2 : 0, iy = swapped ? 0 : 2;
                double tolerance = Math.Max(3, (xMax - xMin) * 0.04);
                bool p1 = Math.Abs(a[ix] - (xMin + 0.25 * (xMax - xMin))) <= tolerance && Math.Abs(a[iy] - (yMin + 0.70 * (yMax - yMin))) <= tolerance &&
                          Math.Abs(b[ix] - (xMin + 0.75 * (xMax - xMin))) <= tolerance && Math.Abs(b[iy] - (yMin + 0.30 * (yMax - yMin))) <= tolerance;
                Check(p1, name + ": la pistola 1 llega a TeknoParrot donde se apunta (X " + a[ix] + "->" + b[ix] + ", Y " + a[iy] + "->" + b[iy] + ")");
                bool p2 = Math.Abs(a[ix + 4] - (xMin + 0.80 * (xMax - xMin))) <= tolerance && Math.Abs(a[iy + 4] - (yMin + 0.10 * (yMax - yMin))) <= tolerance &&
                          Math.Abs(b[ix + 4] - (xMin + 0.20 * (xMax - xMin))) <= tolerance && Math.Abs(b[iy + 4] - (yMin + 0.90 * (yMax - yMin))) <= tolerance;
                Check(p2, name + ": la pistola 2, independiente (X " + a[ix + 4] + "->" + b[ix + 4] + ", Y " + a[iy + 4] + "->" + b[iy + 4] + ")");
            }
            else Check(!a.AsSpan(0, 8).SequenceEqual(b.AsSpan(0, 8)), name + ": la puntería cambia los ejes de TeknoParrot");

            // Botones: qué cambia en TeknoParrot al pulsar cada uno
            var idle = harness.Pressed();
            var seen = new Dictionary<string, string>();
            foreach (var (remote, player) in new[] { (first, 1), (second, 2) })
                foreach (var (bit, label) in new[] { (WiiButtons.B, "B"), (WiiButtons.A, "A"), (WiiButtons.Plus, "Mas"), (WiiButtons.Minus, "Menos") })
                {
                    remote.Buttons = (ushort)bit;
                    Thread.Sleep(120);
                    var pressed = harness.Pressed();
                    pressed.ExceptWith(idle);
                    remote.Buttons = 0;
                    Thread.Sleep(120);
                    var after = harness.Pressed();
                    string what = pressed.Count == 0 ? "(nada)" : string.Join(" + ", pressed);
                    seen["J" + player + " " + label] = what;
                    if (pressed.Count != 0 && !after.SetEquals(idle)) Check(false, name + ": J" + player + " " + label + " se queda pulsado al soltar");
                }
            Console.WriteLine("      " + string.Join("   ", seen.Select(e => e.Key + " = " + e.Value)));
            Check(seen["J1 B"] != "(nada)", name + ": el gatillo del mando 1 pulsa algo en TeknoParrot (" + seen["J1 B"] + ")");
            Check(seen["J2 B"] != "(nada)" && seen["J2 B"] != seen["J1 B"], name + ": el gatillo del mando 2 pulsa otra cosa distinta (" + seen["J2 B"] + ")");

            if (firstProfile)
            {
                firstProfile = false;
                // Sin el foco en la ventana del juego, TeknoParrot no acepta pulsaciones (igual que con el ratón)
                harness.SetFocus(false);
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(120);
                var unfocused = harness.Pressed(); unfocused.ExceptWith(idle);
                first.Buttons = 0; Thread.Sleep(120);
                harness.SetFocus(true);
                Check(unfocused.Count == 0, name + ": sin el foco en el juego no se envían pulsaciones");
                bool saidActive = WaitFor(() => Logged("está en primer plano: mira y botones activos"), 3000);
                harness.SetFocus(false);
                bool saidLost = WaitFor(() => Logged("AVISO: la ventana del juego no está en primer plano"), 3000);
                harness.SetFocus(true);
                Check(saidActive && saidLost, name + ": el registro dice cuándo el juego tiene el foco y cuándo lo pierde");
                Thread.Sleep(300);

                // Disparo fuera de pantalla
                Aim(first, 1.4, 0.5); Thread.Sleep(300);
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(120);
                var off = harness.Pressed(); off.ExceptWith(idle);
                first.Buttons = 0; Thread.Sleep(120);
                Aim(first, 0.5, 0.5);
                Console.WriteLine("      J1 B apuntando fuera = " + (off.Count == 0 ? "(nada)" : string.Join(" + ", off)));

                // Mantener el gatillo y que el mando se apague: no puede quedarse pulsado
                second.Buttons = (ushort)WiiButtons.B; Thread.Sleep(120);
                bool held = !harness.Pressed().SetEquals(idle);
                second.Adapter!.PowerOff(second);
                Thread.Sleep(300);
                Check(held && harness.Pressed().SetEquals(idle), name + ": si un mando se apaga con el gatillo apretado, el botón se suelta");
                second.Buttons = 0;
                second.PressToReconnect();
                WaitFor(() => two != null && second.ChannelsOpen && second.Streaming, 4000);
                Thread.Sleep(300);
            }

            if (name == "HOTD4ELF2")
            {
                // Vibración: ráfagas mientras se mantiene el gatillo (el ajuste por defecto)
                Aim(first, 0.5, 0.5); Thread.Sleep(400);
                int n0 = first.RumbleStarts, other0 = second.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(700);
                int during = first.RumbleStarts - n0;
                first.Buttons = 0;
                bool stops = WaitFor(() => !first.Rumble, 300);
                Thread.Sleep(350);
                Check(during >= 4 && during <= 8 && stops && first.RumbleStarts - n0 <= during + 1 && second.RumbleStarts == other0,
                    name + ": con el gatillo mantenido 0,7 s el mando da " + during + " pulsos, para al soltar y el otro mando no vibra");

                n0 = first.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(30); first.Buttons = 0;
                Thread.Sleep(400);
                Check(first.RumbleStarts - n0 == 1 && !first.Rumble, name + ": un toque corto del gatillo da un solo pulso (" + (first.RumbleStarts - n0) + ")");

                Aim(first, 1.4, 0.5); Thread.Sleep(300);
                n0 = first.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(300); first.Buttons = 0;
                Thread.Sleep(200);
                Check(first.RumbleStarts == n0, name + ": el disparo fuera de pantalla que vale como recarga no vibra");
                Aim(first, 0.5, 0.5); Thread.Sleep(300);

                harness.SetFocus(false);
                n0 = first.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(300); first.Buttons = 0;
                Thread.Sleep(200);
                harness.SetFocus(true);
                Check(first.RumbleStarts == n0, name + ": sin el foco en el juego tampoco vibra");

                n0 = first.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.A; Thread.Sleep(400); first.Buttons = 0;
                Thread.Sleep(200);
                Check(first.RumbleStarts == n0, name + ": el botón A no vibra (solo el gatillo, salvo que el juego pida otra cosa)");
            }

            if (name == "LuigisMansion")
            {
                // En este juego vibran las dos: A (aspiradora) y B (destello)
                Aim(first, 0.5, 0.5); Thread.Sleep(400);
                int n0 = first.RumbleStarts, other0 = second.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.A; Thread.Sleep(700);
                int withA = first.RumbleStarts - n0;
                first.Buttons = 0;
                bool stops = WaitFor(() => !first.Rumble, 300);
                Thread.Sleep(350);
                Check(withA >= 6 && withA <= 14 && stops && first.RumbleStarts - n0 <= withA + 1 && second.RumbleStarts == other0,
                    name + ": con A mantenido 0,7 s el mando da " + withA + " pulsos, para al soltar y el otro mando no vibra");

                n0 = first.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(700);
                int withB = first.RumbleStarts - n0;
                first.Buttons = (ushort)(WiiButtons.A | WiiButtons.B); Thread.Sleep(300);
                first.Buttons = (ushort)WiiButtons.A; Thread.Sleep(300);   // se suelta B con A todavía apretado: sigue
                int before = first.RumbleStarts;
                Thread.Sleep(300);
                bool keeps = first.RumbleStarts > before;
                first.Buttons = 0;
                stops = WaitFor(() => !first.Rumble, 300);
                Check(withB >= 6 && withB <= 14 && keeps && stops, name + ": con B también (" + withB + " pulsos), y al soltar uno de los dos sigue vibrando por el otro");

                n0 = first.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.A; Thread.Sleep(30); first.Buttons = 0;
                Thread.Sleep(400);
                Check(first.RumbleStarts - n0 == 1 && !first.Rumble, name + ": un toque corto de A da un solo pulso (" + (first.RumbleStarts - n0) + ")");

                harness.SetFocus(false);
                n0 = first.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.A; Thread.Sleep(300); first.Buttons = 0;
                Thread.Sleep(200);
                harness.SetFocus(true);
                Check(first.RumbleStarts == n0, name + ": sin el foco en el juego A tampoco vibra");
                Thread.Sleep(300);
            }

            if (name == "LuigisMansion")
            {
                // Ahora con la señal del propio juego: manda el juego, no los botones
                var memory = new FakeMemory();
                var at = memory.Luigi();
                lock (LogLines) LogLines.Clear();
                game = memory;
                Check(WaitFor(() => Logged("señal del juego localizada"), 4000), name + ": localiza el proceso del juego y lo dice en el registro");
                Thread.Sleep(200);
                int n0 = first.RumbleStarts, other0 = second.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.A; Thread.Sleep(500);
                Check(first.RumbleStarts == n0, name + ": con la señal del juego, apretar A ya no vibra por sí solo (" + (first.RumbleStarts - n0) + ")");
                memory[at.Motor1] = 1; Thread.Sleep(700);
                int motor = first.RumbleStarts - n0;
                memory[at.Motor1] = 0;
                bool stops = WaitFor(() => !first.Rumble, 400);
                Thread.Sleep(350);
                Check(motor >= 6 && motor <= 14 && stops && first.RumbleStarts - n0 <= motor + 1 && second.RumbleStarts == other0,
                    name + ": el motor del aspirador del jugador 1 hace vibrar su mando (" + motor + " pulsos en 0,7 s), para con él y el otro mando no vibra");

                n0 = first.RumbleStarts;
                memory[at.Hit1] = 3; Thread.Sleep(60); memory[at.Hit1] = 0;
                bool hitOn = WaitFor(() => first.Rumble, 200);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                bool hitOff = WaitFor(() => !first.Rumble, 600);
                Check(hitOn && hitOff && first.RumbleStarts - n0 == 1 && watch.ElapsedMilliseconds >= 60 && second.RumbleStarts == other0,
                    name + ": un fantasma capturado da un solo pulso largo (" + watch.ElapsedMilliseconds + " ms más tras detectarlo)");

                first.Buttons = 0; second.Buttons = (ushort)WiiButtons.A; Thread.Sleep(150);
                n0 = first.RumbleStarts; other0 = second.RumbleStarts;
                memory[at.Motor2] = 1; Thread.Sleep(500); memory[at.Motor2] = 0;
                WaitFor(() => !second.Rumble, 400);
                Check(second.RumbleStarts - other0 >= 4 && first.RumbleStarts == n0, name + ": el motor del jugador 2 va a su mando (" + (second.RumbleStarts - other0) + " pulsos) y no al del 1");
                second.Buttons = 0;

                Thread.Sleep(1200); // nadie toca el mando 1 desde hace más de lo que dura "despierto"
                n0 = first.RumbleStarts;
                memory[at.Motor1] = 1; memory[at.Hit1] = 3; Thread.Sleep(400);
                Check(first.RumbleStarts == n0, name + ": un mando que nadie toca no vibra aunque el juego lo pida (demostración del juego)");
                Aim(first, 0.62, 0.42); Thread.Sleep(300);   // se mueve la mira sin apretar nada: está en la mano
                int moved = first.RumbleStarts - n0;
                Aim(first, 0.5, 0.5); Thread.Sleep(100);
                memory[at.Motor1] = 0; memory[at.Hit1] = 0;
                Thread.Sleep(1500);                          // quieto otra vez, y la vibración que acaba de dar no lo mantiene despierto
                n0 = first.RumbleStarts;
                memory[at.Motor1] = 1; memory[at.Hit1] = 3; Thread.Sleep(400);
                Check(moved > 0 && first.RumbleStarts == n0 && Logged("Señal del juego: golpe para el mando 1 (no vibra: ese mando lleva un rato sin moverse ni tocarse)"),
                    name + ": un mando que se mueve vibra aunque no se apriete nada (" + moved + " pulsos); quieto otra vez, deja de hacerlo y el golpe queda apuntado en el registro");
                first.Buttons = (ushort)WiiButtons.Plus; Thread.Sleep(300);
                Check(first.RumbleStarts > n0, name + ": en cuanto se toca un botón, vuelve a vibrar");
                harness.SetFocus(false);
                Thread.Sleep(350);
                n0 = first.RumbleStarts;
                Thread.Sleep(400);
                harness.SetFocus(true);
                Check(first.RumbleStarts == n0, name + ": sin el foco en el juego tampoco vibra con la señal del juego");
                memory[at.Motor1] = 0; memory[at.Hit1] = 0; first.Buttons = 0;
                Thread.Sleep(300);

                // El juego se cierra por su cuenta: se vuelve a la vibración por botón
                game = null; memory.Alive = false;
                Thread.Sleep(1300);
                n0 = first.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.A; Thread.Sleep(400); first.Buttons = 0;
                Check(memory.Disposed && first.RumbleStarts - n0 >= 3, name + ": si se pierde el proceso del juego, vuelve a vibrar por botón (" + (first.RumbleStarts - n0) + " pulsos)");
                Thread.Sleep(300);
            }

            if (name == "HOTDSD")
            {
                var memory = new FakeMemory();
                var at = memory.ScarletDawn();
                memory[at.Anyone] = 1; memory[at.Playing1] = 1; memory[at.Shots1] = 10; memory[at.Life1] = 3;
                lock (LogLines) LogLines.Clear();
                game = memory;
                Check(WaitFor(() => Logged("señal del juego localizada"), 4000), name + ": localiza el proceso del juego");
                Thread.Sleep(200);
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(100);
                int n0 = first.RumbleStarts;
                for (int i = 0; i < 4; i++) { memory[at.Shots1] = (byte)(11 + i); Thread.Sleep(150); }
                Thread.Sleep(100);
                int shots = first.RumbleStarts - n0;
                Thread.Sleep(300);
                Check(shots == 4 && first.RumbleStarts - n0 == 4 && !first.Rumble, name + ": un pulso por cada disparo que cuenta el juego (" + shots + " de 4), y ninguno más con el gatillo mantenido");
                first.Buttons = 0; Thread.Sleep(100);

                // Otra versión del ejecutable: la ficha no vale y se queda la vibración por botón
                harness.EndSession(clearHandler: true);
                WaitFor(() => !bridge.SessionActive, 1500);
                string exe = Path.Combine(work, "otro-volcado.exe");
                File.WriteAllText(exe, "otra versión del juego");
                var wrong = new FakeMemory { Path = exe };
                lock (LogLines) LogLines.Clear();
                game = wrong;
                harness.StartSession(profile);
                bool refused = WaitFor(() => Logged("no es la versión para la que está hecha la ficha"), 4000);
                Thread.Sleep(200);
                n0 = first.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(400); first.Buttons = 0; Thread.Sleep(300);
                Check(refused && wrong.Disposed && wrong.Reads == 0 && first.RumbleStarts - n0 >= 3,
                    name + ": con otra versión del ejecutable no se lee su memoria, se avisa y vibra por botón (" + (first.RumbleStarts - n0) + " pulsos)");
                game = null;
            }

            if (name == "DSPS")
            {
                bridge.QuietPresses = 3;
                var memory = new FakeMemory();
                memory[0x301348658] = 0x80 | 0x20;
                lock (LogLines) LogLines.Clear();
                game = memory;
                Check(WaitFor(() => Logged("señal del juego localizada"), 4000), name + ": localiza el proceso del juego");
                Thread.Sleep(200);
                int n0 = first.RumbleStarts;
                for (int i = 0; i < 2; i++) { first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(150); first.Buttons = 0; Thread.Sleep(150); }
                bool quiet = first.RumbleStarts == n0;
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(100); first.Buttons = 0; Thread.Sleep(200);
                bool said = Logged("el juego no ha dado ninguna señal de vibración");
                n0 = first.RumbleStarts;
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(500); first.Buttons = 0; Thread.Sleep(300);
                int byButton = first.RumbleStarts - n0;
                Check(quiet && said && byButton >= 3, name + ": si el juego no da señal, tras 3 pulsaciones se avisa y se vuelve a vibrar por botón (" + byButton + " pulsos)");
                // y si la señal aparece más tarde, vuelve a mandar el juego
                first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(100);
                memory[0x301348658] = 0x40 | 0x20; Thread.Sleep(450);
                n0 = first.RumbleStarts;
                Thread.Sleep(500);
                int held = first.RumbleStarts - n0;
                memory[0x301348658] = 0x80 | 0x20; Thread.Sleep(200);
                Check(held == 0 && first.RumbleStarts - n0 == 1, name + ": cuando el juego empieza a dar señal, vuelve a mandar él (0 pulsos por botón: " + held + "; 1 por el aviso: " + (first.RumbleStarts - n0) + ")");
                first.Buttons = 0; Thread.Sleep(200);
            }

            // Fin de sesión con el gatillo apretado
            first.Buttons = (ushort)WiiButtons.B; Thread.Sleep(120);
            harness.EndSession(clearHandler: name.Length % 2 == 0);
            Check(WaitFor(() => !bridge.SessionActive, 1500), name + ": fin de sesión detectado");
            if (name == "DSPS")
                Check(Logged("Señal de vibración del juego en esta sesión: ") && game is { Disposed: true } &&
              Directory.GetFiles(work, "*-historial.log", SearchOption.AllDirectories).Any(f => File.ReadAllText(f).Contains("DSPS: señal disparo1")), name + ": al terminar deja el resumen de la señal en el registro y suelta la memoria del juego");
            if (name == "HOTD4ELF2")
            {
                Thread.Sleep(450); // lo que tarda en caducar la última renovación de la ráfaga
                int n1 = first.RumbleStarts;
                Thread.Sleep(500);
                Check(!first.Rumble && first.RumbleStarts == n1, name + ": si el juego se cierra con el gatillo apretado, el mando deja de vibrar en menos de medio segundo");
            }
            first.Buttons = 0; Thread.Sleep(120);
        }
        Environment.CurrentDirectory = work;
    }
}
