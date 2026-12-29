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

    private nint _handle;
    public string Name { get; }
    public ulong Base { get; }
    public string? Path { get; }

    private ProcessMemory(nint handle, string name, ulong moduleBase, string? path) { _handle = handle; Name = name; Base = moduleBase; Path = path; }

    /// <summary>Busca el proceso por el nombre de su ejecutable (con o sin ".exe"); si hay varios, el más reciente.</summary>
    public static IGameMemory? Find(string processName)
    {
        string name = processName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length == 0) return null;
        Process? best = null;
        var bestStart = DateTime.MinValue;
        foreach (var process in Process.GetProcessesByName(name))
        {
            DateTime start;
            try { start = process.StartTime; } catch { start = DateTime.MinValue.AddTicks(1); }
            if (best == null || start > bestStart) { best?.Dispose(); best = process; bestStart = start; }
            else process.Dispose();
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
            return new ProcessMemory(handle, name + ".exe (proceso " + best.Id.ToString(CultureInfo.InvariantCulture) + ")", moduleBase, path);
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
    ///   proceso  = nombre del ejecutable del juego, sin ".exe"
    ///   md5      = (opcional) MD5 de los ejecutables para los que vale la ficha, separados por comas;
    ///              con otro ejecutable la ficha no se usa (sus direcciones serían otras)
    ///   motorN   = [método] dirección [&amp; máscara]   vibra mientras la señal esté activa
    ///   disparoN = [método] dirección [&amp; máscara]   un pulso corto (pulso_ms) por cada aviso
    ///   golpeN   = [método] dirección [&amp; máscara]   un pulso largo (golpe_ms) por cada aviso
    ///   jugandoN = dirección                          las señales del jugador N solo cuentan si ese byte no es 0
    ///   jugando  = dirección                          lo mismo para todos los jugadores a la vez
    ///   observa  = dirección, cuántos bytes           (para investigar) cuenta qué bits cambian en ese trozo de
    ///              memoria y lo deja en el registro al terminar la sesión; no hace vibrar nada
    /// Un motorN, disparoN o golpeN admite varias señales separadas por comas: vale cualquiera de ellas.
    /// Un golpe de método "nivel" vibra seguido mientras la señal siga activa (como mucho un segundo).
    /// N es el jugador (1 a 4). En la dirección se lee UN byte. Números en hexadecimal; "base" es donde
    /// está cargado el ejecutable; [x] es el puntero de 64 bits guardado en x. Métodos:
    ///   nivel   (por omisión) activa mientras el byte (con la máscara) no sea 0; como disparo/golpe, avisa al activarse
    ///   cambia  avisa cada vez que el valor cambia a otro distinto de 0 (señales que alternan)
    ///   baja    avisa cada vez que el valor disminuye (munición, vida)
    ///   sube    avisa cada vez que el valor aumenta (contador de disparos)
    /// Las direcciones de estas fichas las averiguó argonlefou para sus programas DemulShooter y U-Shoot
    /// (https://github.com/argonlefou/DemulShooter, https://github.com/argonlefou/U-Shoot), que hacen
    /// mucho más que esto; aquí solo se usan como dato, para las mismas versiones de los juegos.
    /// </summary>
    public const string BuiltIn = @"
; Luigi's Mansion Arcade (VACUUM.exe, volcado original): motor del aspirador y golpe al capturar un fantasma
[Memoria.LuigisMansion]
proceso = VACUUM
md5 = 5120bbe464b35f4cc894238bd9f9e11b, 8ddfab1cd2140670d9437738c9c331c8, 63c70cf8b080c1972e9e753f258e9507
motor1 = [[[base+4F6C98]]+18]+2C
motor2 = [[[base+4F6C98]]+18]+30
; golpe: el aviso de fantasma capturado (sin confirmar: en las pruebas no ha saltado) y la vida que baja
golpe1 = [[[base+4F6C98]]+18]+44, baja [[base+4FB0C0]+48]+550
golpe2 = [[[base+4F6C98]]+18]+48, baja [[base+4FB0C0]+48]+568
observa = [[[base+4F6C98]]+18], 58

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
; dos bits por jugador cada vez que el arma tiene que vibrar (cada bala). La vida de los jugadores no
; se sabe dónde está; lo que sí anota el juego son los otros efectos de la cabina: en Sailor Zombie y
; Dark Escape, la butaca que vibra (dos bits, común a los dos jugadores) y el chorro de aire a la cara
; de cada jugador. Van como golpe (vibración seguida), pero en las pruebas resultaron ser los sustos
; del juego, no los golpes recibidos: ninguno de los tres vibra al recibir daño.
; Deadstorm Pirates (de este no se conoce más que el arma: la línea observa es para averiguar el resto)
[Memoria.DSPS]
proceso = rpcs3
disparo1 = cambia 301348658 & C0
disparo2 = cambia 301348658 & 30
observa = 301348658, 18

; Sailor Zombie
[Memoria.AKB48]
proceso = rpcs3
disparo1 = cambia 300D92248 & C0
disparo2 = cambia 300D92248 & 30
golpe1 = 300D92249 & 06, 300D92248 & 08
golpe2 = 300D92249 & 06, 300D92248 & 04
observa = 300D92248, 18

; Dark Escape 4D
[Memoria.DarkEscape4D]
proceso = rpcs3
disparo1 = cambia 300987370 & C0
disparo2 = cambia 300987370 & 30
golpe1 = 300987371 & 06, 300987370 & 08
golpe2 = 300987371 & 06, 300987370 & 04
observa = 300987370, 18
";

    public const int Players = 4;
    private const ulong SampleEveryMs = 3;
    /// <summary>Lo más que vibra seguido un golpe cuya señal se queda activa.</summary>
    public const ulong HitHoldMs = 1000;
    private const int WatchMax = 0x80;

    private enum Effect { Motor, Shot, Hit }
    private enum Method { Level, Changes, Drops, Rises }

    private sealed class Signal
    {
        public string Key = "";
        public Effect Effect;
        public Method Method;
        public int Player;
        public Address Where = null!;
        public int Mask = 0xFF;
        public int Last = -1;      // -1 = todavía no se ha podido leer
        public bool Active;
        public int Events, Highest;
        public ulong Since, ActiveMs;
    }

    private static readonly Lazy<Ini> BuiltInIni = new(() => Ini.Parse(BuiltIn));

    private readonly object _lock = new();
    private readonly List<Signal> _signals = new();
    private readonly Address?[] _gates = new Address?[Players];
    private Address? _gateAll;
    private readonly List<string> _md5 = new();
    private readonly Reader _reader = new();
    private IGameMemory? _memory;
    private bool _disposed, _everAttached;
    private ulong _lastSample, _nextAlive;
    private readonly bool[] _motor = new bool[Players];
    private readonly int[] _shots = new int[Players], _hits = new int[Players];
    private readonly bool[] _hitHeld = new bool[Players];
    private Address? _watch;
    private byte[] _watchNow = Array.Empty<byte>(), _watchLast = Array.Empty<byte>();
    private int[] _watchFlips = Array.Empty<int>();
    private bool _watchValid;
    private long _watchReads;
    private long _total;

    public string ProcessName { get; private set; } = "";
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
        var keys = userIni.Section(section);
        bool user = keys != null;
        keys ??= BuiltInIni.Value.Section(section);
        if (keys == null) return null;
        var result = new GameSignals { FromUserIni = user };
        foreach (var (rawKey, value) in keys)
        {
            string key = rawKey.Trim().ToLowerInvariant();
            if (key == "proceso") { result.ProcessName = value.Trim(); continue; }
            if (key == "md5")
            {
                foreach (var hash in value.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)) result._md5.Add(hash.Trim().ToLowerInvariant());
                continue;
            }
            if (key == "jugando")
            {
                try { result._gateAll = Address.Parse(value); }
                catch (FormatException ex) { result.Errors.Add("\"" + rawKey + " = " + value + "\": " + ex.Message); }
                continue;
            }
            if (key == "observa")
            {
                try
                {
                    int comma = value.LastIndexOf(',');
                    if (comma < 0) throw new FormatException("falta \", cuántos bytes\"");
                    int count = (int)Math.Min(Address.Hex(value[(comma + 1)..]), (ulong)WatchMax);
                    if (count < 1) throw new FormatException("hay que observar al menos un byte");
                    result._watch = Address.Parse(value[..comma]);
                    result._watchNow = new byte[count];
                    result._watchLast = new byte[count];
                    result._watchFlips = new int[count * 8];
                }
                catch (FormatException ex) { result.Errors.Add("\"" + rawKey + " = " + value + "\": " + ex.Message); }
                continue;
            }
            int digits = key.Length;
            while (digits > 0 && char.IsDigit(key[digits - 1])) digits--;
            string word = key[..digits];
            if (!int.TryParse(key[digits..], NumberStyles.None, CultureInfo.InvariantCulture, out int player) || player < 1 || player > Players)
            {
                result.Errors.Add("\"" + rawKey + "\": falta el número de jugador (1 a " + Players + ") o la clave no existe");
                continue;
            }
            try
            {
                if (word == "jugando") { result._gates[player - 1] = Address.Parse(value); continue; }
                Effect effect;
                if (word == "motor") effect = Effect.Motor;
                else if (word == "disparo") effect = Effect.Shot;
                else if (word == "golpe") effect = Effect.Hit;
                else { result.Errors.Add("\"" + rawKey + "\": clave desconocida (valen proceso, motorN, disparoN, golpeN, jugandoN)"); continue; }
                int copy = 0;
                foreach (var one in value.Split(','))
                {
                var signal = new Signal { Key = copy++ == 0 ? key : key + "(" + copy + ")", Effect = effect, Player = player - 1 };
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
                    signal.Mask = (int)(Address.Hex(text[(amp + 1)..]) & 0xFF);
                    text = text[..amp];
                }
                signal.Where = Address.Parse(text);
                // un motor solo tiene sentido con una señal de nivel; con las otras, cada aviso es un pulso
                if (signal.Effect == Effect.Motor && signal.Method != Method.Level) signal.Effect = Effect.Shot;
                result._signals.Add(signal);
                }
            }
            catch (FormatException ex) { result.Errors.Add("\"" + rawKey + " = " + value + "\": " + ex.Message); }
        }
        if (result.ProcessName.Length == 0) { result.Errors.Add("falta \"proceso = nombre del ejecutable del juego\""); result._signals.Clear(); }
        return result;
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
            foreach (var signal in _signals) { signal.Last = -1; signal.Active = false; }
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
            Span<bool> playing = stackalloc bool[Players];
            bool anyone = _gateAll == null || (_reader.Byte(_gateAll, out int all) && all != 0);
            for (int p = 0; p < Players; p++)
                playing[p] = anyone && (_gates[p] == null || (_reader.Byte(_gates[p]!, out int gate) && gate != 0));
            Span<bool> motor = stackalloc bool[Players];
            Span<bool> held = stackalloc bool[Players];
            foreach (var signal in _signals)
            {
                int value = -1;
                if (playing[signal.Player] && _reader.Byte(signal.Where, out int raw)) value = raw & signal.Mask;
                bool active = false, fired = false;
                switch (signal.Method)
                {
                    case Method.Level: active = value > 0; fired = active && signal.Last == 0; break;
                    // (también desde 0: es como están los bits antes del primer disparo de la partida)
                    case Method.Changes: fired = value > 0 && signal.Last >= 0 && value != signal.Last; break;
                    case Method.Drops: fired = value >= 0 && signal.Last >= 0 && value < signal.Last; break;
                    case Method.Rises: fired = value >= 0 && signal.Last >= 0 && value > signal.Last; break;
                }
                signal.Last = value;
                if (value > signal.Highest) signal.Highest = value;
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
            if (_watch != null)
            {
                if (_reader.Bytes(_watch, _watchNow))
                {
                    if (_watchValid)
                        for (int i = 0; i < _watchNow.Length; i++)
                        {
                            int changed = _watchNow[i] ^ _watchLast[i];
                            for (int bit = 0; changed != 0; bit++, changed >>= 1)
                                if ((changed & 1) != 0) _watchFlips[i * 8 + bit]++;
                        }
                    _watchNow.CopyTo(_watchLast, 0);
                    _watchValid = true;
                    _watchReads++;
                }
                else _watchValid = false;
            }
        }
    }

    private void Detach(ulong now)
    {
        foreach (var signal in _signals)
        {
            if (signal.Active) signal.ActiveMs += now - signal.Since;
            signal.Active = false;
            signal.Last = -1;
        }
        Array.Clear(_motor);
        Array.Clear(_hitHeld);
        _watchValid = false;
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
            foreach (var signal in _signals)
            {
                if (signal.Effect == Effect.Motor)
                {
                    ulong ms = signal.ActiveMs + (signal.Active ? now - signal.Since : 0);
                    parts.Add(signal.Key + " " + signal.Events + " veces (" + (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s, valor más alto " + signal.Highest + ")");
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

    /// <summary>Lo visto en el trozo de memoria de "observa": qué bits han cambiado y cuántas veces. null si no se observa nada.</summary>
    public string? Observed()
    {
        lock (_lock)
        {
            if (_watch == null || !_everAttached) return null;
            if (_watchReads == 0) return "no se ha podido leer";
            var parts = new List<string>();
            for (int i = 0; i < _watchLast.Length; i++)
            {
                string bits = "";
                for (int bit = 7; bit >= 0; bit--)
                    if (_watchFlips[i * 8 + bit] != 0) bits += " b" + bit + "x" + _watchFlips[i * 8 + bit];
                if (bits.Length != 0) parts.Add("+" + i.ToString("X2", CultureInfo.InvariantCulture) + bits + " (queda " + _watchLast[i].ToString("X2", CultureInfo.InvariantCulture) + ")");
            }
            return parts.Count == 0 ? "ningún bit ha cambiado en " + _watchLast.Length + " bytes" : string.Join("; ", parts);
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
                node = new ModuleBase();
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

        public ulong Base => _memory.Base;

        public void Begin(IGameMemory memory) { _memory = memory; _pointers.Clear(); }

        public bool Pointer(ulong at, out ulong value)
        {
            if (_pointers.TryGetValue(at, out value)) return value != 0;
            value = 0;
            // un puntero por debajo de 64 KB no es un puntero: el juego todavía no lo ha rellenado
            if (at >= 0x10000 && _memory.Read(at, _buffer.AsSpan(0, 8))) value = BitConverter.ToUInt64(_buffer, 0);
            if (value < 0x10000) value = 0;
            _pointers[at] = value;
            return value != 0;
        }

        public bool Bytes(Address where, Span<byte> buffer) =>
            where.Resolve(this, out ulong at) && at >= 0x10000 && _memory.Read(at, buffer);

        public bool Byte(Address where, out int value)
        {
            value = 0;
            if (!where.Resolve(this, out ulong at) || at < 0x10000 || !_memory.Read(at, _buffer.AsSpan(0, 1))) return false;
            value = _buffer[0];
            return true;
        }
    }
}
