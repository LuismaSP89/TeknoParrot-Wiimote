using System.Globalization;
using System.Runtime.InteropServices;

namespace TPWiimote.Bt;

/// <summary>
/// Emparejamientos guardados (dirección del mando + clave de enlace). El formato es el del fork de Cemu
/// ('CWBT', versión 1), cifrado con DPAPI del usuario de Windows. Además se leen, sin tocarlos nunca, los
/// emparejamientos que ya tengan Cemu y Dolphin para el mismo adaptador: así los mandos que ya funcionan
/// allí funcionan aquí sin volver a pulsar SYNC.
/// </summary>
public static class Bonds
{
    private static readonly byte[] Magic = { (byte)'C', (byte)'W', (byte)'B', (byte)'T', 1 };

    public static string FileName(string prefix, BtAddr host)
    {
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < 6; i++) { hash ^= host[i]; hash *= 1099511628211UL; }
        return prefix + hash.ToString("x16", CultureInfo.InvariantCulture) + ".bin";
    }

    public static byte[]? Encode(BtAddr host, List<Bond> bonds)
    {
        if (bonds.Count > HciSession.MaxBonds) return null;
        var data = new List<byte>(Magic);
        host.AppendTo(data);
        data.Add((byte)bonds.Count);
        var seen = new HashSet<BtAddr>();
        foreach (var b in bonds)
        {
            if (!HciSession.IsWiiName(b.Name) || b.Address.IsZero || b.Address == host || b.Key.Length != 16 || !seen.Add(b.Address)) return null;
            b.Address.AppendTo(data);
            data.Add((byte)(b.Name == "Nintendo RVL-CNT-01-TR" ? 1 : 0));
            data.AddRange(b.Key);
        }
        return data.ToArray();
    }

    public static List<Bond>? Decode(ReadOnlySpan<byte> data, BtAddr host)
    {
        if (data.Length < 12 || !data[..5].SequenceEqual(Magic) || BtAddr.Read(data, 5) != host ||
            data[11] > HciSession.MaxBonds || data.Length != 12 + 23 * data[11]) return null;
        var result = new List<Bond>();
        for (int i = 0; i < data[11]; ++i)
        {
            int pos = 12 + i * 23;
            if (data[pos + 6] > 1) return null;
            result.Add(new Bond
            {
                Address = BtAddr.Read(data, pos),
                Name = data[pos + 6] != 0 ? "Nintendo RVL-CNT-01-TR" : "Nintendo RVL-CNT-01",
                Key = data.Slice(pos + 7, 16).ToArray(),
            });
        }
        return Encode(host, result) == null ? null : result;
    }

    public static bool Save(string path, BtAddr host, List<Bond> bonds)
    {
        try
        {
            var plain = Encode(host, bonds);
            if (plain == null) return false;
            var sealedData = Protect(plain, true);
            Array.Clear(plain);
            if (sealedData == null) return false;
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, sealedData);
            File.Move(temp, path, true);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Lista vacía si el fichero no existe; null si existe pero no se puede leer o es de otro adaptador.</summary>
    public static List<Bond>? Load(string path, BtAddr host)
    {
        try
        {
            if (!File.Exists(path)) return new List<Bond>();
            var info = new FileInfo(path);
            if (info.Length == 0 || info.Length > 16384) return null;
            var plain = Protect(File.ReadAllBytes(path), false);
            if (plain == null) return null;
            var result = Decode(plain, host);
            Array.Clear(plain);
            return result;
        }
        catch { return null; }
    }

    /// <summary>Para diagnóstico: de qué adaptador es un fichero de emparejamientos y cuántos mandos guarda.</summary>
    public static bool Peek(string path, out BtAddr host, out int count)
    {
        host = default; count = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > 16384) return false;
            var plain = Protect(File.ReadAllBytes(path), false);
            if (plain == null || plain.Length < 12 || !plain.AsSpan(0, 5).SequenceEqual(Magic)) return false;
            host = BtAddr.Read(plain, 5);
            var bonds = Decode(plain, host);
            Array.Clear(plain);
            if (bonds == null) return false;
            count = bonds.Count;
            return true;
        }
        catch { return false; }
    }

    /// <summary>Claves del passthrough de Dolphin:"LinkKeys = aa:bb:cc:dd:ee:ff=clave en hex,...".</summary>
    public static List<Bond> LoadDolphin(string iniPath, ushort vid, ushort pid)
    {
        var result = new List<Bond>();
        try
        {
            if (!File.Exists(iniPath)) return result;
            var ini = Ini.Load(iniPath);
            const string section = "BluetoothPassthrough";
            // Solo valen si Dolphin usa este mismo adaptador (VID/PID en decimal; -1 = automático).
            int iniVid = ini.GetInt(section, "VID", -1), iniPid = ini.GetInt(section, "PID", -1);
            if (iniVid >= 0 && iniPid >= 0 && (iniVid != vid || iniPid != pid)) return result;
            foreach (var entry in ini.Get(section, "LinkKeys", "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Trim().Split('=');
                if (parts.Length != 2 || !BtAddr.TryParse(parts[0], out var address)) continue;
                var hex = parts[1].Trim();
                if (hex.Length != 32) continue;
                var key = new byte[16];
                bool ok = true;
                for (int i = 0; i < 16 && ok; i++)
                    ok = byte.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out key[i]);
                if (ok && !address.IsZero) result.Add(new Bond { Address = address, Name = "Nintendo RVL-CNT-01", Key = key });
            }
        }
        catch { }
        return result;
    }

    /// <summary>
    /// Une los emparejamientos propios con los de Cemu y Dolphin. Los propios mandan, salvo que el otro
    /// fichero sea más reciente (el mando se volvió a emparejar allí después).
    /// </summary>
    public static List<Bond>? LoadMerged(string ownPath, BtAddr host, ushort vid, ushort pid,
        IEnumerable<string> cemuDirs, IEnumerable<string> dolphinInis, List<string> notes)
    {
        var own = Load(ownPath, host);
        if (own == null) return null;
        DateTime ownTime = File.Exists(ownPath) ? File.GetLastWriteTimeUtc(ownPath) : DateTime.MinValue;
        var sources = new List<(string label, DateTime time, List<Bond> bonds)>();
        foreach (var dir in cemuDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var name in new[] { FileName("usb-bluetooth-bonds-", host), "usb-bluetooth-bonds.bin" })
            {
                var path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;
                var bonds = Load(path, host);
                if (bonds != null && bonds.Count != 0) sources.Add(("Cemu", File.GetLastWriteTimeUtc(path), bonds));
            }
        }
        foreach (var iniPath in dolphinInis.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var bonds = LoadDolphin(iniPath, vid, pid);
            if (bonds.Count != 0) sources.Add(("Dolphin", File.GetLastWriteTimeUtc(iniPath), bonds));
        }
        foreach (var (label, time, bonds) in sources.OrderByDescending(s => s.time))
        {
            int added = 0, updated = 0;
            foreach (var bond in bonds)
            {
                if (bond.Address == host) continue;
                var existing = own.FirstOrDefault(b => b.Address == bond.Address);
                if (existing == null)
                {
                    if (own.Count >= HciSession.MaxBonds) continue;
                    own.Add(bond); ++added;
                }
                else if (time > ownTime && !existing.Key.AsSpan().SequenceEqual(bond.Key))
                {
                    existing.Key = bond.Key; ++updated;
                }
            }
            if (added != 0 || updated != 0) notes.Add("emparejamientos tomados de " + label + ": " + added + " nuevos, " + updated + " actualizados");
        }
        return own;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public IntPtr Data;
    }

    private static byte[]? Protect(byte[] input, bool encrypt)
    {
        var pinned = GCHandle.Alloc(input, GCHandleType.Pinned);
        try
        {
            var source = new Blob { Size = input.Length, Data = pinned.AddrOfPinnedObject() };
            Blob output;
            bool ok = encrypt
                ? CryptProtectData(ref source, "TPWiimote", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref source, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) return null;
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            LocalFree(output.Data);
            return result;
        }
        finally { pinned.Free(); }
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
