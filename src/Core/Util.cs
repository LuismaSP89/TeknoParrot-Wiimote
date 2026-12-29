using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace TPWiimote;

/// <summary>Registro a fichero (y opcionalmente a consola). Nunca lanza excepciones.</summary>
public static class Log
{
    private static readonly object Sync = new();
    private static StreamWriter? _file;
    private static string? _history;
    public static Action<string>? Sink;
    public static bool Verbose;

    public static void Open(string path)
    {
        lock (Sync)
        {
            try
            {
                _file?.Dispose();
                _file = null;
                _history = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", Path.GetFileNameWithoutExtension(path) + "-historial.log");
                if (File.Exists(path))
                {
                    var old = Path.ChangeExtension(path, ".anterior.log");
                    try { File.Copy(path, old, true); } catch { }
                }
                _file = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch { _file = null; }
        }
    }

    public static void Info(string text)
    {
        var line = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + text;
        lock (Sync)
        {
            try { _file?.WriteLine(line); } catch { }
            try { Sink?.Invoke(text); } catch { }
        }
    }

    /// <summary>
    /// Apunta una línea en el historial (el registro normal solo guarda las dos últimas sesiones; esto se
    /// va acumulando). Es para lo poco que interesa comparar entre partidas, como la señal de vibración.
    /// </summary>
    public static void Keep(string text)
    {
        lock (Sync)
        {
            if (_history == null) return;
            try
            {
                // que no crezca sin límite: pasado 1 MB se empieza de nuevo
                if (File.Exists(_history) && new FileInfo(_history).Length > 1 << 20) File.Delete(_history);
                File.AppendAllText(_history, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + text + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }
    }

    public static void Debug(string text)
    {
        if (Verbose) Info(text);
    }
}

/// <summary>Reloj monótono en milisegundos (Environment.TickCount64 va a saltos de 15,6 ms).</summary>
public static class Clock
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();
    public static ulong Ms => (ulong)Watch.ElapsedMilliseconds + 100000; // nunca 0: el 0 significa "sin fecha" en la sesión HCI
    public static double Seconds => Watch.Elapsed.TotalSeconds;
}

/// <summary>Dirección Bluetooth en el orden de bytes de HCI (invertido respecto a como se escribe).</summary>
public readonly struct BtAddr : IEquatable<BtAddr>
{
    private readonly ulong _value;
    private BtAddr(ulong value) { _value = value; }

    public static BtAddr Read(ReadOnlySpan<byte> bytes, int offset = 0)
    {
        ulong v = 0;
        for (int i = 0; i < 6; i++) v |= (ulong)bytes[offset + i] << (8 * i);
        return new BtAddr(v);
    }

    public byte this[int index] => (byte)(_value >> (8 * index));
    public bool IsZero => _value == 0;

    public byte[] ToArray()
    {
        var b = new byte[6];
        for (int i = 0; i < 6; i++) b[i] = this[i];
        return b;
    }

    public void AppendTo(List<byte> list)
    {
        for (int i = 0; i < 6; i++) list.Add(this[i]);
    }

    /// <summary>Formato habitual aa:bb:cc:dd:ee:ff.</summary>
    public override string ToString()
    {
        var sb = new StringBuilder(17);
        for (int i = 5; i >= 0; i--)
        {
            sb.Append(this[i].ToString("x2", CultureInfo.InvariantCulture));
            if (i > 0) sb.Append(':');
        }
        return sb.ToString();
    }

    /// <summary>Lee aa:bb:cc:dd:ee:ff (orden escrito) y devuelve la dirección en orden HCI.</summary>
    public static bool TryParse(string text, out BtAddr address)
    {
        address = default;
        var parts = text.Trim().Split(':', '-');
        if (parts.Length != 6) return false;
        var bytes = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            if (!byte.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b)) return false;
            bytes[5 - i] = b;
        }
        address = Read(bytes);
        return true;
    }

    public bool Equals(BtAddr other) => _value == other._value;
    public override bool Equals(object? obj) => obj is BtAddr other && Equals(other);
    public override int GetHashCode() => _value.GetHashCode();
    public static bool operator ==(BtAddr a, BtAddr b) => a._value == b._value;
    public static bool operator !=(BtAddr a, BtAddr b) => a._value != b._value;
}

/// <summary>INI mínimo: secciones, clave = valor, comentarios con ';' o '#'. No distingue mayúsculas.</summary>
public sealed class Ini
{
    private readonly Dictionary<string, Dictionary<string, string>> _sections = new(StringComparer.OrdinalIgnoreCase);

    public static Ini Parse(string text)
    {
        var ini = new Ini();
        var section = "";
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                section = line[1..^1].Trim();
                ini.Section(section, true);
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            ini.Section(section, true)![line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return ini;
    }

    public static Ini Load(string path)
    {
        try { return Parse(File.ReadAllText(path)); }
        catch { return new Ini(); }
    }

    public Dictionary<string, string>? Section(string name, bool create = false)
    {
        if (_sections.TryGetValue(name, out var s)) return s;
        if (!create) return null;
        s = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _sections[name] = s;
        return s;
    }

    public IEnumerable<string> SectionNames => _sections.Keys.ToList();

    public string? Get(string section, string key)
    {
        return _sections.TryGetValue(section, out var s) && s.TryGetValue(key, out var v) ? v : null;
    }

    public string Get(string section, string key, string fallback) => Get(section, key) ?? fallback;

    public int GetInt(string section, string key, int fallback)
    {
        return int.TryParse(Get(section, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    public double GetDouble(string section, string key, double fallback)
    {
        return double.TryParse(Get(section, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    public bool GetBool(string section, string key, bool fallback)
    {
        var v = Get(section, key);
        if (v == null) return fallback;
        v = v.ToLowerInvariant();
        if (v is "1" or "si" or "sí" or "true" or "yes") return true;
        if (v is "0" or "no" or "false") return false;
        return fallback;
    }

    /// <summary>Cambia o añade un valor en el fichero conservando comentarios y el resto del texto.</summary>
    public static void SetValue(string path, string section, string key, string value)
    {
        var lines = File.Exists(path) ? File.ReadAllText(path).Replace("\r", "").Split('\n').ToList() : new List<string>();
        int sectionStart = -1, sectionEnd = lines.Count;
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (t.Length < 2 || t[0] != '[' || t[^1] != ']') continue;
            if (sectionStart >= 0) { sectionEnd = i; break; }
            if (string.Equals(t[1..^1].Trim(), section, StringComparison.OrdinalIgnoreCase)) sectionStart = i;
        }
        if (sectionStart < 0)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
            lines.Add("[" + section + "]");
            lines.Add(key + " = " + value);
        }
        else
        {
            int found = -1;
            for (int i = sectionStart + 1; i < sectionEnd; i++)
            {
                var t = lines[i].TrimStart();
                if (t.Length == 0 || t[0] == ';' || t[0] == '#') continue;
                int eq = t.IndexOf('=');
                if (eq > 0 && string.Equals(t[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase)) { found = i; break; }
            }
            if (found >= 0) lines[found] = key + " = " + value;
            else
            {
                int insert = sectionEnd;
                while (insert > sectionStart + 1 && lines[insert - 1].Trim().Length == 0) insert--;
                lines.Insert(insert, key + " = " + value);
            }
        }
        File.WriteAllText(path, string.Join("\r\n", lines), new UTF8Encoding(false));
    }
}
