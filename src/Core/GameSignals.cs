using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace TPWiimote;

/// <summary>Memoria del proceso de un juego en marcha. Solo se lee: nunca se escribe en el juego.</summary>
public interface IGameMemory : IDisposable
{
    /// <summary>Cómo nombrarlo en el registro.</summary>
    string Name { get; }
    /// <summary>Dirección donde está cargado el ejecutable ("base" en las direcciones de [Memoria]).</summary>
    ulong Base { get; }
    /// <summary>Ruta del ejecutable, para comprobar que es la versión de la ficha; null si no se sabe.</summary>
    string? Path { get; }
    /// <summary>Bytes de un puntero del juego: 4 si es un programa de 32 bits, 8 si es de 64.</summary>
    int PointerSize { get; }
    bool Alive { get; }
    bool Read(ulong address, Span<byte> buffer);
}

/// <summary>La memoria de un proceso de Windows, abierta solo para leer.</summary>
public sealed class ProcessMemory : IGameMemory
{
    private const uint VmRead = 0x0010, QueryLimited = 0x1000, Synchronize = 0x00100000;

    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadProcessMemory(nint process, nuint address, ref byte buffer, nuint size, out nuint read);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsWow64Process(nint process, out bool wow64);

    private nint _handle;
    public string Name { get; }
    public ulong Base { get; }
    public string? Path { get; }
    public int PointerSize { get; }

    private ProcessMemory(nint handle, string name, ulong moduleBase, string? path, int pointerSize)
    {
        _handle = handle; Name = name; Base = moduleBase; Path = path; PointerSize = pointerSize;
    }

    /// <summary>
    /// Busca el proceso por el nombre de su ejecutable (con o sin ".exe"; varios nombres posibles, separados
    /// por comas); si hay varios en marcha, el más reciente.
    /// </summary>
    public static IGameMemory? Find(string processName)
    {
        Process? best = null;
        string bestName = "";
        var bestStart = DateTime.MinValue;
        foreach (var one in processName.Split(','))
        {
            string name = one.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (name.Length == 0) continue;
            foreach (var process in Process.GetProcessesByName(name))
            {
                DateTime start;
                try { start = process.StartTime; } catch { start = DateTime.MinValue.AddTicks(1); }
                if (best == null || start > bestStart) { best?.Dispose(); best = process; bestStart = start; bestName = name; }
                else process.Dispose();
            }
        }
        if (best == null) return null;
        using (best)
        {
            ulong moduleBase;
            string? path;
            try { var module = best.MainModule; moduleBase = (ulong)(module?.BaseAddress ?? 0); path = module?.FileName; }
            catch { return null; } // recién creado o de otro usuario: se reintentará
            if (moduleBase == 0) return null;
            nint handle = OpenProcess(VmRead | QueryLimited | Synchronize, false, best.Id);
            if (handle == 0) return null;
            // un programa de 32 bits en Windows de 64 (WOW64) guarda punteros de 4 bytes
            int pointerSize = !Environment.Is64BitOperatingSystem || (IsWow64Process(handle, out bool wow64) && wow64) ? 4 : 8;
            return new ProcessMemory(handle, bestName + ".exe (proceso " + best.Id.ToString(CultureInfo.InvariantCulture) + ")", moduleBase, path, pointerSize);
        }
    }

    public bool Alive => _handle != 0 && WaitForSingleObject(_handle, 0) == 0x102; // WAIT_TIMEOUT = sigue en marcha

    public bool Read(ulong address, Span<byte> buffer)
    {
        if (_handle == 0 || buffer.Length == 0) return false;
        return ReadProcessMemory(_handle, (nuint)address, ref MemoryMarshal.GetReference(buffer), (nuint)buffer.Length, out var read) &&
               read == (nuint)buffer.Length;
    }

    public void Dispose()
    {
        nint handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0) CloseHandle(handle);
    }
}

/// <summary>
/// La vibración que pide el propio juego. Las recreativas avisaban al arma de cuándo vibrar; TeknoParrot
/// descarta ese aviso, pero el juego lo sigue anotando en su memoria. Aquí se lee de ahí (solo lectura)
/// y se traduce a tres cosas por jugador: motor encendido, disparos y golpes.
///
/// Cada juego lo guarda en un sitio distinto, así que hace falta una ficha por juego: las de
/// <see cref="BuiltIn"/> o una sección [Memoria.Perfil] en TPWiimote.ini (misma sintaxis; la del ini manda).
/// Sin ficha, o si la señal no aparece, la vibración sigue al botón como siempre.
/// </summary>
public sealed class GameSignals : IDisposable
{
    /// <summary>
    /// Fichas incluidas. Formato de cada sección [Memoria.Perfil] (Perfil = ProfileName de TeknoParrot):
    ///   proceso  = nombre del ejecutable del juego, sin ".exe" (si puede ser uno de varios, separados por comas)
    ///   md5      = (opcional) MD5 de los ejecutables para los que vale la ficha, separados por comas;
    ///              con otro ejecutable la ficha no se usa (sus direcciones serían otras)
    ///   motorN   = [método] dirección [&amp; máscara]   vibra mientras la señal esté activa
    ///   disparoN = [método] dirección [&amp; máscara]   un pulso corto (pulso_ms) por cada aviso
    ///   golpeN   = [método] dirección [&amp; máscara]   un pulso largo (golpe_ms) por cada aviso: un golpe recibido
    ///              o cualquier otro efecto de la cabina (butaca que vibra, chorro de aire, ventilador)
    ///   jugandoN = dirección [&amp; máscara] [= valor]   las señales del jugador N solo cuentan si ese byte no es 0
    ///              (o, con "= valor", si vale exactamente eso; con "!= valor", si vale cualquier otra cosa)
    ///   jugando  = dirección [&amp; máscara] [= valor]   lo mismo para todos los jugadores a la vez
    /// Si un juego tiene varias versiones que anotan lo mismo en sitios distintos, cada una de las otras va
    /// en su sección [Memoria.Perfil.Versión], con su propio "jugando" (que es lo que dice cuál está
    /// cargada) y sus señales; "proceso" y "md5" son los de [Memoria.Perfil].
    /// Un motorN, disparoN o golpeN admite varias señales separadas por comas: vale cualquiera de ellas.
    /// Un jugando o jugandoN admite varias condiciones separadas por comas: tienen que cumplirse todas.
    /// Un golpe de método "nivel" vibra seguido mientras la señal siga activa (como mucho un segundo).
    /// N es el jugador (1 a 4). En la dirección se lee UN byte; con ":2" o ":4" detrás de la dirección, un
    /// número de 2 bytes o de 4 (el de 4, con signo; así se comparan también los números con decimales
    /// de 4 bytes, que se ordenan igual). Números en hexadecimal; "base" es donde está cargado el
    /// ejecutable; "base.Nombre" es la variable que el ejecutable exporta con ese nombre (los emuladores
    /// publican así dónde tienen la memoria de la máquina emulada: no depende de la versión del
    /// emulador); [x] es el puntero guardado en x (de 4 bytes si el juego es un programa de 32 bits,
    /// de 8 si es de 64). Métodos:
    ///   nivel   (por omisión) activa mientras el byte (con la máscara) no sea 0; como disparo/golpe, avisa al activarse
    ///   cambia  avisa cada vez que el valor cambia a otro distinto de 0 (señales que alternan)
    ///   baja    avisa cada vez que el valor disminuye (munición, vida)
    ///   sube    avisa cada vez que el valor aumenta (contador de disparos)
    /// Las direcciones de estas fichas las averiguó argonlefou para sus programas DemulShooter y U-Shoot
    /// (https://github.com/argonlefou/DemulShooter, https://github.com/argonlefou/U-Shoot), que hacen
    /// mucho más que esto; aquí solo se usan como dato, para las mismas versiones de los juegos.
    /// </summary>
    public const string BuiltIn = @"
; Luigi's Mansion Arcade (VACUUM.exe, volcado original): el motor del aspirador, y un golpe cuando baja la
; vida. (El aviso de fantasma capturado que conoce U-Shoot, en +44 y +48 de la misma estructura, no
; salta en el juego real.)
[Memoria.LuigisMansion]
proceso = VACUUM
md5 = 5120bbe464b35f4cc894238bd9f9e11b, 8ddfab1cd2140670d9437738c9c331c8, 63c70cf8b080c1972e9e753f258e9507
motor1 = [[[base+4F6C98]]+18]+2C
motor2 = [[[base+4F6C98]]+18]+30
golpe1 = baja [[base+4FB0C0]+48]+550
golpe2 = baja [[base+4FB0C0]+48]+568

; The House of the Dead: Scarlet Dawn (versión SDET). El juego no expone la vibración del arma: un
; disparo es cada vez que sube su contador de disparos y un golpe cada vez que baja la vida. (La munición
; no sirve: al recargar o cambiar de arma pasa por 0.) La otra versión (SDEE) guarda todo en otro sitio.
[Memoria.HOTDSD]
proceso = Hodzero-Win64-Shipping
md5 = cde48c217d04caa64ee24a72f73dcce4
jugando = base+3238B58
jugando1 = [base+3087750]+231
jugando2 = [base+3087750]+232
disparo1 = sube [base+3087750]+3A0
disparo2 = sube [base+3087750]+478
golpe1 = baja [base+3087750]+364
golpe2 = baja [base+3087750]+43C

; Juegos de System 357 (RPCS3): la memoria de la consola emulada empieza en 300000000. El juego alterna
; dos bits por jugador cada vez que el arma tiene que vibrar (cada bala). Al recibir un golpe la cabina
; no hacía nada y la vida no se sabe dónde está. Lo que sí anota el juego son los demás efectos de la
; cabina, que aquí también se convierten en vibración (como golpe: vibra seguido mientras duran): la
; butaca que vibra (dos bits, común a los dos jugadores), el chorro de aire a la cara de cada jugador
; y, en Dark Escape, su ventilador. Saltan sobre todo con los sustos.
; Deadstorm Pirates (solo se le conoce el arma: sus bits de butaca están fijos)
[Memoria.DSPS]
proceso = rpcs3
disparo1 = cambia 301348658 & C0
disparo2 = cambia 301348658 & 30

; Sailor Zombie
[Memoria.AKB48]
proceso = rpcs3
disparo1 = cambia 300D92248 & C0
disparo2 = cambia 300D92248 & 30
golpe1 = 300D92249 & 06, 300D92248 & 08
golpe2 = 300D92249 & 06, 300D92248 & 04

; Dark Escape 4D
[Memoria.DarkEscape4D]
proceso = rpcs3
disparo1 = cambia 300987370 & C0
disparo2 = cambia 300987370 & 30
golpe1 = 300987371 & 06, 300987370 & 08, 300987370 & 02
golpe2 = 300987371 & 06, 300987370 & 04, 300987370 & 01

; Razing Storm (versión RST100): solo el arma; los demás bits de sus salidas son luces de la cabina.
; Solo cuenta con el juego cargado (el texto NBGI de su placa de E/S en su sitio).
[Memoria.RazingStorm]
proceso = rpcs3
jugando = 300D044A8 = 4E, 300D044A9 = 42, 300D044AA = 47, 300D044AB = 49
disparo1 = cambia 300D043C8 & C0
disparo2 = cambia 300D043C8 & 30

; Time Crisis 4 (System Super 256, emulador PCSX2x6; versión TSF100 del juego). El emulador descarta
; las órdenes de retroceso y el juego tampoco las anota en un sitio conocido: un disparo es cada vez
; que baja la munición de una de las cuatro armas y un golpe cada vez que baja la vida. Todo está en
; la memoria de la consola emulada, que el emulador publica en su variable EEmem. Solo cuenta con el
; juego cargado (el texto TSF100 en su sitio) y en partida (estado 3).
[Memoria.timecrs4]
proceso = pcsx2-qtx64-avx2, pcsx2-qtx64
jugando = [base.EEmem]+5ABEC0 = 54, [base.EEmem]+5ABEC3 = 31, [base.EEmem]+5ABEC5 = 30, [base.EEmem]+5ACB58 = 3
disparo1 = baja [base.EEmem]+A6D9C4, baja [base.EEmem]+A6D9C8, baja [base.EEmem]+A6D9CC, baja [base.EEmem]+A6D9D0
golpe1 = baja [base.EEmem]+A6D854

; Time Crisis 3 (System 246, emulador PCSX2x6). Igual que el 4: un disparo cada vez que baja la
; munición de una de las cuatro armas y un golpe cada vez que baja la vida, con el juego cargado y en
; partida (estado 1). Cada versión del juego lo guarda en un sitio: la sección principal es la TST1
; (Japón, texto TST-01A) y las otras dos, la TST2 (exportación) y la TST3 (Estados Unidos).
[Memoria.timecrs3]
proceso = pcsx2-qtx64-avx2, pcsx2-qtx64
jugando = [base.EEmem]+348D80 = 54, [base.EEmem]+348D84 = 30, [base.EEmem]+348D85 = 31, [base.EEmem]+348D86 = 41, [base.EEmem]+3776B8 = 1
disparo1 = baja [base.EEmem]+187A534, baja [base.EEmem]+187A538, baja [base.EEmem]+187A53C, baja [base.EEmem]+187A540
golpe1 = baja [base.EEmem]+187A3C0

[Memoria.timecrs3.TST2]
jugando = [base.EEmem]+34B630 = 54, [base.EEmem]+34B634 = 30, [base.EEmem]+34B635 = 32, [base.EEmem]+34B636 = 41, [base.EEmem]+37A138 = 1
disparo1 = baja [base.EEmem]+187D034, baja [base.EEmem]+187D038, baja [base.EEmem]+187D03C, baja [base.EEmem]+187D040
golpe1 = baja [base.EEmem]+187CEC0

[Memoria.timecrs3.TST3]
jugando = [base.EEmem]+34AB90 = 54, [base.EEmem]+34AB94 = 30, [base.EEmem]+34AB95 = 33, [base.EEmem]+34AB96 = 41, [base.EEmem]+3795B8 = 1
disparo1 = baja [base.EEmem]+187C434, baja [base.EEmem]+187C438, baja [base.EEmem]+187C43C, baja [base.EEmem]+187C440
golpe1 = baja [base.EEmem]+187C2C0

; Time Crisis 5 (ES3X, TimeCrisisGame-Win64-Shipping.exe original). El arma, como en los juegos de
; System 357: dos bits que se alternan con cada bala; por si TeknoParrot no los moviera, también cuenta
; cada bala que baja de la munición. Un golpe cada vez que baja la vida.
[Memoria.TC5]
proceso = TimeCrisisGame-Win64-Shipping
md5 = 5297b9296708d4f83181f244ee2bc3db
disparo1 = cambia base+18609B8 & C0, baja [[[[[base+185BE18]+1C]+8]+70]+1FC]+170
golpe1 = baja [[[[[base+185BE18]+1C]+8]+70]+1FC]+10

; Juegos de Linux (Lindbergh, Raw Thrills) con el cargador ElfLdr2 de TeknoParrot: el juego va dentro de
; BudgieLoader.exe, en sus direcciones de siempre. Como ese ejecutable no dice qué juego lleva, la ficha
; solo cuenta si en un punto de su código están los bytes de la versión conocida.
; Too Spicy (apacheM.elf): el retroceso del arma, un bit de las salidas de la cabina, y un golpe cada vez
; que baja la vida. Solo en partida (no en la demostración).
[Memoria.2SpicyElf2]
proceso = BudgieLoader
jugando = 82EFC63 = B8, 82EFC64 = 30, 82EFC65 = 24, [867B10C]+27, [867B10C]+2D = 1
disparo1 = [A89F944] & 40
golpe1 = baja [867B10C]+78

; Terminator Salvation (versión 1.25). El juego no anota el retroceso (TeknoParrot no emula la placa del
; arma): un disparo es cada vez que baja la munición y un golpe cada vez que baja la vida, en partida
; (estado 1) y con ese jugador jugando (3). Las armas de munición infinita no avisan.
[Memoria.Terminator]
proceso = BudgieLoader
jugando = 811F6A0 = 83, 811F6A1 = 2C, 811F6A2 = B5, 88CD028:4 = 1
jugando1 = 88CC240:4 = 3
jugando2 = 88CC2BC:4 = 3
disparo1 = baja 88DBF68:4
disparo2 = baja 88DBF7C:4
golpe1 = baja 88CC298:4
golpe2 = baja 88CC314:4

; Haunted Museum (Taito Type X2, game.exe 1.00 JPN): el motor del arma, un bit por jugador de las salidas
; de la cabina, y un golpe cada vez que baja la vida (un número con decimales) de quien está jugando.
[Memoria.HauntedMuseum]
proceso = game
md5 = ea27e06f3f918697fe9f924e728f5e80
jugando1 = base+975EB0 = 1
jugando2 = base+975EF4 = 1
motor1 = base+1E27022 & 04
motor2 = base+1E27022 & 02
golpe1 = baja base+975F6C:4
golpe2 = baja base+975F8C:4

; Haunted Museum II (game.exe del volcado de Fright Fear Land): el retroceso y el motor del arma, dos
; bits por jugador de las salidas de la cabina, y un golpe cada vez que baja la vida.
[Memoria.HauntedMuseumII]
proceso = game
md5 = 8372323ffceebfd064707064ac00c043, 264d671b83282a09701b27f2249c5d0d
jugando1 = base+C37364 = 1
jugando2 = base+C3736C = 1
disparo1 = base+2B140B4 & 20
disparo2 = base+2B140B4 & 10
motor1 = base+2B140B6 & 04
motor2 = base+2B140B6 & 02
golpe1 = baja base+C39C88:4
golpe2 = baja base+C39C94:4

; Castlevania: The Arcade (HCV.exe del 22-4-2009). La cabina solo tiene luces: un golpe cada vez que
; baja la vida y un disparo cada vez que se gasta un arma secundaria. El látigo vibra por botón
; ([Vibracion.Castlevania] origen = ambos). Sin partida, la vida vale 10000 (2710).
[Memoria.Castlevania]
proceso = HCV
md5 = 8a6dd00e254df6ad68a944da8add6235
jugando1 = base+326B48:4 != 2710
jugando2 = base+326D08:4 != 2710
disparo1 = baja base+326B58
disparo2 = baja base+326D18
golpe1 = baja base+326B48:4
golpe2 = baja base+326D08:4

; Lethal Enforcers 3 (game.exe original del 15-4-2005). El retroceso no se puede leer sin tocar el juego,
; así que el gatillo vibra por botón ([Vibracion.LethalEnforcers3] origen = ambos); de la memoria sale
; el golpe: cada vez que baja la vida, en partida (escena 17) y con ese jugador jugando.
[Memoria.LethalEnforcers3]
proceso = game
md5 = 1d338c452c7b087bc7aad823a74bb023
jugando = base+294234 = 11
jugando1 = base+2945D0 = 1
jugando2 = base+2945D4 = 1
golpe1 = baja [base+2945C8]+6C:4
golpe2 = baja [base+2945CC]+6C:4
";

    public const int Players = 4;
    private const ulong SampleEveryMs = 3;
    /// <summary>Lo más que vibra seguido un golpe cuya señal se queda activa.</summary>
    public const ulong HitHoldMs = 1000;

    private enum Effect { Motor, Shot, Hit }
    private enum Method { Level, Changes, Drops, Rises }

    private sealed class Signal
    {
        public string Key = "";
        public Effect Effect;
        public Method Method;
        public int Player;
        public int Version;        // índice en _versions
        public Address Where = null!;
        public int Size = 1;
        public long Mask = -1;     // -1 = sin máscara
        public long Last = Unread;
        public bool Active;
        public int Events;
        public ulong Since, ActiveMs;
    }

    /// <summary>Valor de una señal que todavía no se ha podido leer.</summary>
    private const long Unread = long.MinValue;

    /// <summary>"dirección[:tamaño]": lo que hay antes de los dos puntos y cuántos bytes se leen (1, 2 o 4).</summary>
    private static Address Sized(string text, out int size)
    {
        size = 1;
        int colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            string digits = text[(colon + 1)..].Trim();
            if (digits is not ("1" or "2" or "4")) throw new FormatException("detrás de \":\" va el tamaño en bytes: 1, 2 o 4");
            size = digits[0] - '0';
            text = text[..colon];
        }
        return Address.Parse(text);
    }

    /// <summary>Un número escrito en la ficha, como lo daría una lectura de ese tamaño (el de 4 bytes, con signo).</summary>
    private static long Typed(string text, int size)
    {
        ulong value = Address.Hex(text);
        return size == 4 ? (int)(uint)value : size == 2 ? (ushort)value : (byte)value;
    }

    /// <summary>
    /// Una condición de "jugando": el valor (con la máscara) no es 0 o, con "= valor", vale eso o, con
    /// "!= valor", no lo vale.
    /// </summary>
    private sealed class Gate
    {
        public Address Where = null!;
        public int Size = 1;
        public long Mask = -1;
        public long Equal;
        public bool HasEqual, Not;

        public static List<Gate> Parse(string value)
        {
            var list = new List<Gate>();
            foreach (var one in value.Split(','))
            {
                var gate = new Gate();
                string text = one, equal = "", mask = "";
                int eq = text.IndexOf('=');
                if (eq >= 0)
                {
                    gate.HasEqual = true;
                    equal = text[(eq + 1)..];
                    gate.Not = eq > 0 && text[eq - 1] == '!';
                    text = text[..(gate.Not ? eq - 1 : eq)];
                }
                int amp = text.IndexOf('&');
                if (amp >= 0) { mask = text[(amp + 1)..]; text = text[..amp]; }
                gate.Where = Sized(text, out gate.Size);
                if (amp >= 0) gate.Mask = (long)Address.Hex(mask);
                if (gate.HasEqual) gate.Equal = Typed(equal, gate.Size);
                list.Add(gate);
            }
            return list;
        }

        public static bool All(List<Gate>? gates, Reader reader)
        {
            if (gates == null) return true;
            foreach (var gate in gates)
            {
                if (!reader.Value(gate.Where, gate.Size, out long value)) return false;
                if (gate.Mask != -1) value &= gate.Mask;
                if (!gate.HasEqual ? value == 0 : (value == gate.Equal) == gate.Not) return false;
            }
            return true;
        }
    }

    private static readonly Lazy<Ini> BuiltInIni = new(() => Ini.Parse(BuiltIn));

    private readonly object _lock = new();
    private readonly List<Signal> _signals = new();
    /// <summary>Una versión del juego: sus condiciones de "jugando" y si se la ha visto cargada.</summary>
    private sealed class Version
    {
        public string Name = "";
        public List<Gate>? All;
        public readonly List<Gate>?[] Players = new List<Gate>?[GameSignals.Players];
        public bool Seen;
    }

    private readonly List<Version> _versions = new();
    private readonly List<string> _md5 = new();
    private readonly Reader _reader = new();
    private IGameMemory? _memory;
    private bool _disposed, _everAttached;
    private ulong _lastSample, _nextAlive;
    private readonly bool[] _motor = new bool[Players];
    private readonly int[] _shots = new int[Players], _hits = new int[Players];
    private readonly bool[] _hitHeld = new bool[Players];
    private long _total;

    public string ProcessName { get; private set; } = "";
    /// <summary>El ejecutable (o los posibles ejecutables) del juego, para el registro.</summary>
    public string ProcessLabel => string.Join(" o ", ProcessName.Split(',').Select(n => n.Trim()).Where(n => n.Length != 0)
        .Select(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n : n + ".exe"));
    /// <summary>Líneas de la ficha que no se han entendido.</summary>
    public readonly List<string> Errors = new();
    public int Count => _signals.Count;
    public bool FromUserIni { get; private set; }

    public bool Attached => Volatile.Read(ref _memory) != null;
    /// <summary>¿Se llegó a leer del juego en algún momento de la sesión?</summary>
    public bool EverAttached => _everAttached;
    /// <summary>Avisos recibidos del juego desde que empezó la sesión (0 = todavía no ha dado señal).</summary>
    public long Total => Interlocked.Read(ref _total);
    public bool Motor(int player) => player >= 0 && player < Players && _motor[player];
    public int Shots(int player) => player >= 0 && player < Players ? _shots[player] : 0;
    public int Hits(int player) => player >= 0 && player < Players ? _hits[player] : 0;
    /// <summary>¿Sigue activa ahora mismo una señal de golpe de ese jugador? (como mucho <see cref="HitHoldMs"/>)</summary>
    public bool HitHeld(int player) => player >= 0 && player < Players && _hitHeld[player];

    /// <summary>¿Hay ficha para este perfil? La del ini del usuario manda sobre la incluida.</summary>
    public static GameSignals? FromIni(Ini userIni, string profileName)
    {
        string section = "Memoria." + profileName;
        bool user = userIni.Section(section) != null;
        var source = user ? userIni : BuiltInIni.Value;
        var keys = source.Section(section);
        if (keys == null) return null;
        var result = new GameSignals { FromUserIni = user };
        result.Read(keys, "");
        // las otras versiones del juego: [Memoria.Perfil.Versión]
        foreach (var name in source.SectionNames)
            if (name.Length > section.Length + 1 && name.StartsWith(section + ".", StringComparison.OrdinalIgnoreCase) && source.Section(name) is { } more)
                result.Read(more, name[(section.Length + 1)..].Trim());
        if (result.ProcessName.Length == 0) { result.Errors.Add("falta \"proceso = nombre del ejecutable del juego\""); result._signals.Clear(); }
        return result;
    }

    private void Read(Dictionary<string, string> keys, string versionName)
    {
        var result = this;
        var version = new Version { Name = versionName };
        int index = _versions.Count;
        _versions.Add(version);
        string label = versionName.Length == 0 ? "" : versionName + " ";
        foreach (var (rawKey, value) in keys)
        {
            string key = rawKey.Trim().ToLowerInvariant();
            if (key == "proceso") { if (index == 0) result.ProcessName = value.Trim(); continue; }
            if (key == "md5")
            {
                if (index == 0)
                    foreach (var hash in value.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)) result._md5.Add(hash.Trim().ToLowerInvariant());
                continue;
            }
            if (key == "jugando")
            {
                try { version.All = Gate.Parse(value); }
                catch (FormatException ex) { result.Errors.Add("\"" + label + rawKey + " = " + value + "\": " + ex.Message); }
                continue;
            }
            int digits = key.Length;
            while (digits > 0 && char.IsDigit(key[digits - 1])) digits--;
            string word = key[..digits];
            if (!int.TryParse(key[digits..], NumberStyles.None, CultureInfo.InvariantCulture, out int player) || player < 1 || player > Players)
            {
                result.Errors.Add("\"" + label + rawKey + "\": falta el número de jugador (1 a " + Players + ") o la clave no existe");
                continue;
            }
            try
            {
                if (word == "jugando") { version.Players[player - 1] = Gate.Parse(value); continue; }
                Effect effect;
                if (word == "motor") effect = Effect.Motor;
                else if (word == "disparo") effect = Effect.Shot;
                else if (word == "golpe") effect = Effect.Hit;
                else { result.Errors.Add("\"" + label + rawKey + "\": clave desconocida (valen proceso, motorN, disparoN, golpeN, jugandoN)"); continue; }
                int copy = 0;
                foreach (var one in value.Split(','))
                {
                    var signal = new Signal { Key = label + (copy++ == 0 ? key : key + "(" + copy + ")"), Effect = effect, Player = player - 1, Version = index };
                    string text = one.Trim();
                    int space = text.IndexOfAny(new[] { ' ', '\t' });
                    string first = (space < 0 ? text : text[..space]).ToLowerInvariant();
                    if (first is "nivel" or "cambia" or "baja" or "sube")
                    {
                        signal.Method = first == "cambia" ? Method.Changes : first == "baja" ? Method.Drops : first == "sube" ? Method.Rises : Method.Level;
                        text = space < 0 ? "" : text[space..];
                    }
                    int amp = text.IndexOf('&');
                    if (amp >= 0)
                    {
                        signal.Mask = (long)Address.Hex(text[(amp + 1)..]);
                        text = text[..amp];
                    }
                    signal.Where = Sized(text, out signal.Size);
                    // un motor solo tiene sentido con una señal de nivel; con las otras, cada aviso es un pulso
                    if (signal.Effect == Effect.Motor && signal.Method != Method.Level) signal.Effect = Effect.Shot;
                    result._signals.Add(signal);
                }
            }
            catch (FormatException ex) { result.Errors.Add("\"" + label + rawKey + " = " + value + "\": " + ex.Message); }
        }
    }

    /// <summary>
    /// ¿Es este ejecutable una de las versiones para las que está hecha la ficha? Sin "md5" en la ficha, o
    /// sin saber qué fichero es, se da por bueno. Lee el fichero entero: no llamar desde el hilo de los mandos.
    /// </summary>
    public bool Accepts(string? path, out string found)
    {
        found = "";
        if (_md5.Count == 0 || string.IsNullOrEmpty(path)) return true;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            found = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(stream)).ToLowerInvariant();
        }
        catch { return true; } // no se puede leer el fichero: no hay con qué comparar
        return _md5.Contains(found);
    }

    /// <summary>Empieza a leer de ese proceso. Devuelve false si ya no hace falta (la sesión terminó).</summary>
    public bool Attach(IGameMemory memory)
    {
        lock (_lock)
        {
            if (_disposed || _memory != null) return false;
            foreach (var signal in _signals) { signal.Last = Unread; signal.Active = false; }
            Array.Clear(_motor);
            _nextAlive = 0;
            _everAttached = true;
            Volatile.Write(ref _memory, memory);
            return true;
        }
    }

    /// <summary>Lee las señales. Se puede llamar todo lo a menudo que se quiera: solo lee cada pocos milisegundos.</summary>
    public void Sample(ulong now)
    {
        lock (_lock)
        {
            var memory = _memory;
            if (memory == null || now - _lastSample < SampleEveryMs) return;
            _lastSample = now;
            if (now >= _nextAlive)
            {
                _nextAlive = now + 1000;
                if (!memory.Alive) { Detach(now); return; }
            }
            _reader.Begin(memory);
            Span<bool> playing = stackalloc bool[_versions.Count * Players];
            for (int v = 0; v < _versions.Count; v++)
            {
                var version = _versions[v];
                bool anyone = Gate.All(version.All, _reader);
                if (anyone) version.Seen = true;
                for (int p = 0; p < Players; p++)
                    playing[v * Players + p] = anyone && Gate.All(version.Players[p], _reader);
            }
            Span<bool> motor = stackalloc bool[Players];
            Span<bool> held = stackalloc bool[Players];
            foreach (var signal in _signals)
            {
                long value = Unread;
                if (playing[signal.Version * Players + signal.Player] && _reader.Value(signal.Where, signal.Size, out long raw))
                    value = signal.Mask == -1 ? raw : raw & signal.Mask;
                bool read = value != Unread, before = signal.Last != Unread;
                bool active = false, fired = false;
                switch (signal.Method)
                {
                    case Method.Level: active = read && value != 0; fired = active && signal.Last == 0; break;
                    // (también desde 0: es como están los bits antes del primer disparo de la partida)
                    case Method.Changes: fired = read && value != 0 && before && value != signal.Last; break;
                    case Method.Drops: fired = read && before && value < signal.Last; break;
                    case Method.Rises: fired = read && before && value > signal.Last; break;
                }
                signal.Last = value;
                if (signal.Effect == Effect.Motor)
                {
                    if (active && !signal.Active) { signal.Since = now; signal.Events++; _total++; }
                    else if (!active && signal.Active) signal.ActiveMs += now - signal.Since;
                    signal.Active = active;
                    motor[signal.Player] |= active;
                }
                else
                {
                    if (fired)
                    {
                        signal.Events++;
                        _total++;
                        if (signal.Effect == Effect.Hit) _hits[signal.Player]++; else _shots[signal.Player]++;
                    }
                    if (signal.Method == Method.Level)
                    {
                        if (active && !signal.Active) signal.Since = now;
                        else if (!active && signal.Active) signal.ActiveMs += now - signal.Since;
                        signal.Active = active;
                        if (active && signal.Effect == Effect.Hit && now - signal.Since < HitHoldMs) held[signal.Player] = true;
                    }
                }
            }
            for (int p = 0; p < Players; p++) { _motor[p] = motor[p]; _hitHeld[p] = held[p]; }
        }
    }

    private void Detach(ulong now)
    {
        foreach (var signal in _signals)
        {
            if (signal.Active) signal.ActiveMs += now - signal.Since;
            signal.Active = false;
            signal.Last = Unread;
        }
        Array.Clear(_motor);
        Array.Clear(_hitHeld);
        var memory = _memory;
        Volatile.Write(ref _memory, null);
        memory?.Dispose();
    }

    /// <summary>Lo que ha dado de sí la señal en esta sesión, para el registro. null si nunca se llegó a leer.</summary>
    public string? Summary()
    {
        lock (_lock)
        {
            if (!_everAttached) return null;
            ulong now = Clock.Ms;
            var parts = new List<string>();
            // con varias versiones del juego solo se cuenta la que estaba cargada (o la principal, si ninguna)
            bool several = _versions.Count > 1, anySeen = several && _versions.Any(v => v.All != null && v.Seen);
            foreach (var signal in _signals)
            {
                if (several && (anySeen ? !(_versions[signal.Version].All != null && _versions[signal.Version].Seen) : signal.Version != 0)) continue;
                if (signal.Effect == Effect.Motor)
                {
                    ulong ms = signal.ActiveMs + (signal.Active ? now - signal.Since : 0);
                    parts.Add(signal.Key + " " + signal.Events + " veces (" + (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s)");
                }
                else if (signal.Method == Method.Level && signal.Effect == Effect.Hit)
                {
                    ulong ms = signal.ActiveMs + (signal.Active ? now - signal.Since : 0);
                    parts.Add(signal.Key + " " + signal.Events + (ms != 0 ? " (" + (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s)" : ""));
                }
                else parts.Add(signal.Key + " " + signal.Events);
            }
            return string.Join("; ", parts);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            Detach(Clock.Ms);
        }
    }

    // ---------------------------------------------------------------------------------------------

    /// <summary>Una dirección de [Memoria]: números en hexadecimal, "base", sumas y [punteros].</summary>
    public abstract class Address
    {
        public abstract bool Resolve(Reader reader, out ulong value);

        private sealed class Constant : Address
        {
            public ulong Value;
            public override bool Resolve(Reader reader, out ulong value) { value = Value; return true; }
        }

        private sealed class ModuleBase : Address
        {
            public override bool Resolve(Reader reader, out ulong value) { value = reader.Base; return true; }
        }

        private sealed class Exported : Address
        {
            public string Name = "";
            public override bool Resolve(Reader reader, out ulong value) => reader.Export(Name, out value);
        }

        private sealed class Sum : Address
        {
            public Address Left = null!;
            public ulong Offset;
            public bool Negative;
            public override bool Resolve(Reader reader, out ulong value)
            {
                if (!Left.Resolve(reader, out value)) return false;
                value = Negative ? value - Offset : value + Offset;
                return true;
            }
        }

        private sealed class Pointer : Address
        {
            public Address Inner = null!;
            public override bool Resolve(Reader reader, out ulong value)
            {
                value = 0;
                return Inner.Resolve(reader, out ulong at) && reader.Pointer(at, out value);
            }
        }

        public static ulong Hex(string text)
        {
            string t = text.Trim();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
            if (t.Length == 0 || !ulong.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value))
                throw new FormatException("\"" + text.Trim() + "\" no es un número hexadecimal");
            return value;
        }

        public static Address Parse(string text)
        {
            int position = 0;
            var result = Expression(text, ref position);
            Skip(text, ref position);
            if (position != text.Length) throw new FormatException("sobra \"" + text[position..].Trim() + "\"");
            return result;
        }

        private static void Skip(string text, ref int position)
        {
            while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
        }

        private static ulong Number(string text, ref int position)
        {
            Skip(text, ref position);
            int start = position;
            while (position < text.Length && (Uri.IsHexDigit(text[position]) || text[position] is 'x' or 'X')) position++;
            if (position == start) throw new FormatException("falta un número hexadecimal" + (start < text.Length ? " antes de \"" + text[start..] + "\"" : " al final"));
            return Hex(text[start..position]);
        }

        private static Address Expression(string text, ref int position)
        {
            Skip(text, ref position);
            Address node;
            if (position < text.Length && text[position] == '[')
            {
                position++;
                var inner = Expression(text, ref position);
                Skip(text, ref position);
                if (position >= text.Length || text[position] != ']') throw new FormatException("falta un \"]\"");
                position++;
                node = new Pointer { Inner = inner };
            }
            else if (string.Compare(text, position, "base", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
            {
                position += 4;
                if (position < text.Length && text[position] == '.')
                {
                    int start = ++position;
                    while (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) || text[position] == '_')) position++;
                    if (position == start) throw new FormatException("falta el nombre de la variable detrás de \"base.\"");
                    node = new Exported { Name = text[start..position] };
                }
                else node = new ModuleBase();
            }
            else node = new Constant { Value = Number(text, ref position) };
            while (true)
            {
                Skip(text, ref position);
                if (position >= text.Length || text[position] is not ('+' or '-')) return node;
                bool negative = text[position++] == '-';
                node = new Sum { Left = node, Offset = Number(text, ref position), Negative = negative };
            }
        }
    }

    /// <summary>Lecturas de una pasada: cada puntero se lee una sola vez aunque lo usen varias señales.</summary>
    public sealed class Reader
    {
        private IGameMemory _memory = null!;
        private readonly Dictionary<ulong, ulong> _pointers = new();
        private readonly byte[] _buffer = new byte[8];

        private readonly Dictionary<string, ulong> _exports = new();

        public ulong Base => _memory.Base;

        public void Begin(IGameMemory memory)
        {
            if (!ReferenceEquals(memory, _memory)) _exports.Clear();
            _memory = memory;
            _pointers.Clear();
        }

        /// <summary>
        /// Dirección de una variable que el ejecutable exporta por su nombre (se busca una sola vez por
        /// proceso, en la tabla de exportaciones de su imagen cargada, como hace U-Shoot con PCSX2x6).
        /// </summary>
        public bool Export(string name, out ulong value)
        {
            if (!_exports.TryGetValue(name, out value)) _exports[name] = value = FindExport(name);
            return value != 0;
        }

        private ulong FindExport(string name)
        {
            ulong image = _memory.Base;
            Span<byte> header = stackalloc byte[0x400];
            if (image == 0 || !_memory.Read(image, header)) return 0;
            int pe = BitConverter.ToInt32(header[0x3C..]);
            if (pe <= 0 || pe > header.Length - 0x90 || header[pe] != 'P' || header[pe + 1] != 'E') return 0;
            int magic = BitConverter.ToUInt16(header[(pe + 24)..]);
            uint exportRva = BitConverter.ToUInt32(header[(pe + (magic == 0x20B ? 0x88 : 0x78))..]); // PE32+ o PE32
            if (exportRva == 0) return 0;
            Span<byte> directory = stackalloc byte[40];
            if (!_memory.Read(image + exportRva, directory)) return 0;
            int count = BitConverter.ToInt32(directory[24..]);
            uint functions = BitConverter.ToUInt32(directory[28..]), names = BitConverter.ToUInt32(directory[32..]), ordinals = BitConverter.ToUInt32(directory[36..]);
            if (count <= 0 || count > 20000 || name.Length > 200) return 0;
            byte[] nameRvas = new byte[count * 4], nameOrdinals = new byte[count * 2];
            if (!_memory.Read(image + names, nameRvas) || !_memory.Read(image + ordinals, nameOrdinals)) return 0;
            Span<byte> text = stackalloc byte[name.Length + 1];
            Span<byte> rva = stackalloc byte[4];
            for (int i = 0; i < count; i++)
            {
                if (!_memory.Read(image + BitConverter.ToUInt32(nameRvas, i * 4), text) || text[name.Length] != 0) continue;
                bool same = true;
                for (int c = 0; c < name.Length && same; c++) same = text[c] == name[c];
                if (!same) continue;
                if (!_memory.Read(image + functions + 4u * BitConverter.ToUInt16(nameOrdinals, i * 2), rva)) return 0;
                uint at = BitConverter.ToUInt32(rva);
                return at == 0 ? 0 : image + at;
            }
            return 0;
        }

        public bool Pointer(ulong at, out ulong value)
        {
            if (_pointers.TryGetValue(at, out value)) return value != 0;
            value = 0;
            // un puntero por debajo de 64 KB no es un puntero: el juego todavía no lo ha rellenado
            if (at >= 0x10000)
            {
                if (_memory.PointerSize == 4) { if (_memory.Read(at, _buffer.AsSpan(0, 4))) value = BitConverter.ToUInt32(_buffer, 0); }
                else if (_memory.Read(at, _buffer.AsSpan(0, 8))) value = BitConverter.ToUInt64(_buffer, 0);
            }
            if (value < 0x10000) value = 0;
            _pointers[at] = value;
            return value != 0;
        }

        /// <summary>El número de 1, 2 o 4 bytes que hay en esa dirección (el de 4, con signo).</summary>
        public bool Value(Address where, int size, out long value)
        {
            value = 0;
            if (!where.Resolve(this, out ulong at) || at < 0x10000 || !_memory.Read(at, _buffer.AsSpan(0, size))) return false;
            value = size == 4 ? BitConverter.ToInt32(_buffer, 0) : size == 2 ? BitConverter.ToUInt16(_buffer, 0) : _buffer[0];
            return true;
        }
    }
}
