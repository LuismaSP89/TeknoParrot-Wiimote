// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
// Port a C# de src/input/api/Wiimote/usb/UsbBluetoothProtocol.h del fork LuismaSP89/Cemu
// (a su vez derivado de CemuX, GamesExObscura). Se ha quitado todo lo del altavoz del mando.

using System.Globalization;
using System.Text;

namespace TPWiimote.Bt;

public sealed class Channel
{
    public ushort Local, Peer;
    public byte ConnectId, ConfigId;
    public bool InboundConfigured, OutboundConfigured;
    public bool Ready => Peer != 0 && InboundConfigured && OutboundConfigured;
}

public sealed class Remote
{
    public BtAddr Address;
    public string Name = "";
    public ushort Handle = 0xffff;
    public Channel Control = new(), Interrupt = new();
    public bool Connecting;
    public bool Authenticated, Authenticating, Bonded, Incoming;
    public bool KeyRejected; // el mando rechazó nuestra clave guardada en su última reconexión
    public bool AltPin;      // emparejar con la dirección del mando como PIN (estilo 1+2) en vez de la nuestra (SYNC)
    public ulong Progress;
    public List<byte> Assembly = new();
    public Queue<byte[]> Reports = new();
    public uint Outstanding;
    public uint ClassOfDevice;
    public int Seat = -1;    // puesto de jugador (0..3) mientras está conectado, -1 si no
    public ulong LastUsed;   // mayor = conectado más recientemente
    public byte Mode;        // modo del enlace: 0 activo, 2 sniff
    public ushort SniffSlots;
    public uint SniffTries;
    public ulong SniffAt;
    public uint ReportCount, Rate, RateSkip = 3;
    public byte HeldId;      // petición del canal de datos recibida antes de terminar la autenticación
    public ushort HeldPeer;
    public bool Ready => Handle != 0xffff && Authenticated && Control.Ready && Interrupt.Ready;
}

public sealed class Bond
{
    public BtAddr Address;
    public string Name = "";
    public byte[] Key = new byte[16];
}

/// <summary>
/// Máquina de estados BR/EDR + HID independiente del transporte: hace de "consola" para los mandos.
/// Todos los métodos se llaman con el cerrojo del host tomado.
/// </summary>
public sealed class HciSession
{
    public const int MaxRemotes = 4; // mandos conectados a la vez
    public const int MaxBonds = 8;   // mandos recordados

    private ulong _now, _deadline, _nextInquiry, _syncUntil, _useCounter;
    private ushort _pending, _aclMtu, _aclLimit, _manufacturer, _subversion;
    private byte _credits = 1, _id, _hciVersion;
    private uint _inflight, _malformed, _bondRevision;
    private uint _inquiryResults, _nameAccepted, _nameRejected, _capacityRejected;
    private uint _linkRevision;
    private ushort _linkCommandHandle = 0xffff;
    private ulong _rateAt;
    private readonly List<string> _notes = new();
    private uint _staleLinks;
    private ulong _resetAt;
    private string _rejectedNameList = "";
    private bool _ready, _inquiry, _inquiryCancel, _closing;
    private BtAddr _local;
    private string _status = "Desactivado", _error = "";
    private readonly List<Remote> _remotes = new();
    private readonly Dictionary<BtAddr, byte[]> _keys = new();
    private readonly Dictionary<BtAddr, ulong> _rejectedNames = new();
    private readonly Dictionary<BtAddr, int> _seats = new();
    private readonly Queue<byte[]> _commands = new();
    private readonly List<(ushort Handle, byte[] Data, ulong At)> _early = new();
    private readonly List<byte[]> _acl = new();

    public static ushort Read16(ReadOnlySpan<byte> b, int p) => (ushort)(b[p] | (b[p + 1] << 8));
    private static void Put16(List<byte> b, int n) { b.Add((byte)(n & 255)); b.Add((byte)((n >> 8) & 255)); }

    public static bool IsWiiName(string name) => name == "Nintendo RVL-CNT-01" || name == "Nintendo RVL-CNT-01-TR";

    // Algunos mandos no oficiales dan una variante del nombre oficial. Todo lo que siga
    // identificándose como RVL-CNT-01 se trata con el nombre canónico.
    public static string CanonicalWiiName(string name)
    {
        if (IsWiiName(name)) return name;
        if (!name.Contains("RVL-CNT-01", StringComparison.Ordinal) || name.Contains("RVL-CNT-01-UC", StringComparison.Ordinal)) return "";
        return name.Contains("-TR", StringComparison.Ordinal) ? "Nintendo RVL-CNT-01-TR" : "Nintendo RVL-CNT-01";
    }

    public void Start(ulong now)
    {
        // Enlaces heredados de un transporte que se cayó: el adaptador puede seguir manteniéndolos y el
        // mando parece conectado (LEDs encendidos) sin que nadie lo lea. Se cuelgan antes del reset.
        var stale = new List<ushort>();
        foreach (var r in _remotes) if (r.Handle != 0xffff) stale.Add(r.Handle);
        _now = now; _ready = false; _error = ""; _commands.Clear(); _acl.Clear();
        _pending = 0; _credits = 1; _inquiry = false; _nextInquiry = now;
        _inquiryCancel = false; _closing = false; _syncUntil = 0;
        _remotes.Clear(); _keys.Clear(); _bondRevision = 0; _useCounter = 0;
        _rejectedNames.Clear();
        _inquiryResults = _nameAccepted = _nameRejected = _capacityRejected = 0;
        _rejectedNameList = "";
        _aclLimit = 0; _aclMtu = 0; _inflight = 0;
        _staleLinks = (uint)stale.Count; _resetAt = 0;
        _rateAt = 0; _notes.Clear(); ++_linkRevision; _early.Clear();
        foreach (var handle in stale) { var b = new List<byte>(); Put16(b, handle); b.Add(0x13); Command(0x0406, b); }
        if (stale.Count == 0) Command(0x0c03);
        else _resetAt = now + 750;
        _status = "Iniciando el adaptador Bluetooth";
    }

    public void Tick(ulong now)
    {
        _now = now;
        if (_pending != 0 && now >= _deadline) Fail("El adaptador no respondió a un comando HCI");
        if (_closing || _error.Length != 0) return;
        if (_resetAt != 0 && now >= _resetAt) Reset();
        foreach (var gone in _rejectedNames.Where(e => e.Value <= now).Select(e => e.Key).ToList()) _rejectedNames.Remove(gone);
        foreach (var r in _remotes.ToArray())
        {
            if (r.Handle == 0xffff && r.Connecting && now - r.Progress > 20000) r.Connecting = false;
            if (r.Handle != 0xffff && !r.Ready && now - r.Progress > 15000) Disconnect(r);
        }
        RefreshSeats();
        foreach (var r in _remotes)
            if (r.Ready && r.Mode != 2 && r.SniffTries < 3 && now >= r.SniffAt) RequestSniff(r);
        UpdateRates(now);
        int connected = _remotes.Count(r => r.Ready);
        bool connecting = _remotes.Any(r => r.Connecting || (r.Handle != 0xffff && !r.Ready));
        // Los mandos nuevos (SYNC rojo) deben poder encontrarse aunque ya haya jugadores guardados.
        bool allowInquiry = connected < MaxRemotes;
        if (!allowInquiry) CancelInquiry();
        if (_ready && allowInquiry && !connecting && !_inquiry && now >= _nextInquiry && _pending == 0 && _commands.Count == 0)
        {
            // Las búsquedas de fondo son cortas para no quitar ancho de banda a los mandos conectados.
            // Durante una ventana de emparejamiento duran 5,12 s: los mandos no oficiales suelen fallar con 1,28 s.
            Command(0x0401, 0x33, 0x8b, 0x9e, (byte)(now < _syncUntil ? 4 : 1), 0);
            _inquiry = true; _nextInquiry = now + 5000;
        }
    }

    public uint LinkRevision => _linkRevision;

    public string LinkSummary()
    {
        var text = new StringBuilder();
        for (int seat = 0; seat < MaxRemotes; ++seat)
            foreach (var r in _remotes)
                if (r.Ready && r.Seat == seat)
                {
                    text.Append(text.Length == 0 ? "Informes por segundo: mando " : ", mando ").Append(seat + 1).Append(": ")
                        .Append(r.RateSkip != 0 ? "..." : r.Rate.ToString(CultureInfo.InvariantCulture)).Append(" (").Append(ModeName(r)).Append(')');
                }
        return text.ToString();
    }

    public List<string> TakeNotes()
    {
        var copy = new List<string>(_notes);
        _notes.Clear();
        return copy;
    }

    public void RequestSync() { _nextInquiry = _now; _syncUntil = _now + 30000; }
    public bool SyncActive => _now < _syncUntil;
    public bool Ready => _ready && !_closing && _error.Length == 0;

    public void BeginShutdown()
    {
        if (_closing) return;
        _closing = true; _commands.Clear(); _acl.Clear(); _inquiryCancel = false; CancelInquiry();
        foreach (var r in _remotes)
            if (r.Handle != 0xffff) { var b = new List<byte>(); Put16(b, r.Handle); b.Add(0x13); Command(0x0406, b); }
        _status = "Desconectando los mandos antes de soltar el adaptador";
    }

    public bool ShutdownPending => _pending != 0 || _commands.Count != 0 || _remotes.Any(r => r.Handle != 0xffff);
    public BtAddr LocalAddress => _local;
    public uint BondRevision => _bondRevision;

    // El más recientemente conectado primero.
    public List<Bond> Bonds()
    {
        var result = new List<Bond>();
        foreach (var r in _remotes.Where(r => r.Bonded).OrderByDescending(r => r.LastUsed))
            if (_keys.TryGetValue(r.Address, out var key)) result.Add(new Bond { Address = r.Address, Name = r.Name, Key = (byte[])key.Clone() });
        return result;
    }

    public bool RestoreBonds(List<Bond> bonds)
    {
        if (bonds.Count > MaxBonds || _remotes.Any(r => r.Handle != 0xffff)) return false;
        var seen = new HashSet<BtAddr>();
        foreach (var b in bonds)
            if (!IsWiiName(b.Name) || b.Address == _local || b.Address.IsZero || b.Key.Length != 16 || !seen.Add(b.Address)) return false;
        _remotes.Clear(); _keys.Clear();
        ulong recency = (ulong)bonds.Count;
        foreach (var b in bonds)
        {
            _remotes.Add(new Remote { Address = b.Address, Name = b.Name, Bonded = true, LastUsed = recency-- });
            _keys[b.Address] = (byte[])b.Key.Clone();
        }
        _useCounter = (ulong)bonds.Count;
        return true;
    }

    public string Status => _status;
    public string Error => _error;
    public IReadOnlyList<Remote> Remotes => _remotes;
    public ushort Manufacturer => _manufacturer;
    public ushort Subversion => _subversion;
    public byte HciVersion => _hciVersion;
    public uint MalformedPackets => _malformed;

    public string DiscoverySummary() =>
        "búsqueda: resultados=" + _inquiryResults + " nombres_aceptados=" + _nameAccepted + " nombres_rechazados=" + _nameRejected +
        " sin_sitio=" + _capacityRejected + " rechazados=[" + _rejectedNameList + "]";

    public void TransportFailed(string reason = "")
    {
        Fail(reason.Length == 0 ? "El transporte USB del adaptador falló o se desconectó" : "El transporte USB del adaptador falló (" + reason + ")");
    }

    public byte[]? TakeCommand()
    {
        if (_error.Length != 0 || _pending != 0 || _credits == 0 || _commands.Count == 0) return null;
        var b = _commands.Dequeue();
        _pending = Read16(b, 0); --_credits; _deadline = _now + 2000;
        if ((_pending == 0x080d || _pending == 0x0803) && b.Length >= 5) _linkCommandHandle = (ushort)(Read16(b, 3) & 0xfff);
        return b;
    }

    public byte[]? TakeAcl()
    {
        if (!Ready) return null;
        while (_acl.Count != 0 && _inflight < _aclLimit)
        {
            var b = _acl[0];
            _acl.RemoveAt(0);
            var r = ByHandle((ushort)(Read16(b, 0) & 0xfff));
            if (r == null) continue;
            ++r.Outstanding; ++_inflight;
            return b;
        }
        return null;
    }

    public bool WriteReport(BtAddr a, ReadOnlySpan<byte> report)
    {
        var r = ByAddress(a);
        if (!Ready || r == null || !r.Ready || report.Length == 0 || report.Length > 22 || _acl.Count > 384) return false;
        var b = new byte[report.Length + 1];
        b[0] = 0xa2;
        report.CopyTo(b.AsSpan(1));
        return Acl(r, r.Interrupt.Peer, b);
    }

    /// <summary>null = mando no disponible; vacío = sin informes pendientes.</summary>
    public byte[]? ReadReport(BtAddr a)
    {
        var r = ByAddress(a);
        if (!Ready || r == null || !r.Ready) return null;
        return r.Reports.Count == 0 ? Array.Empty<byte>() : r.Reports.Dequeue();
    }

    public void Event(ReadOnlySpan<byte> b) { HandleEvent(b); RefreshSeats(); }
    public void AclInput(ReadOnlySpan<byte> b) { HandleAcl(b); RefreshSeats(); }

    private void HandleEvent(ReadOnlySpan<byte> b)
    {
        if (b.Length < 2 || b[1] != b.Length - 2) { ++_malformed; return; }
        byte ev = b[0];
        var p = b[2..];
        if (ev == 0x0e)
        {
            if (p.Length < 4) { ++_malformed; return; }
            _credits = p[0];
            ushort op = Read16(p, 1);
            if (op != _pending) return;
            _pending = 0;
            if (p[3] != 0)
            {
                if (op == 0x0402) { _inquiry = false; _inquiryCancel = false; return; }
                // política de enlace de un mando que acaba de irse, o adaptador sin sniff: se queda en modo activo
                if (op == 0x080d) { SniffRefused(p[3]); return; }
                Fail("El adaptador rechazó un comando HCI (0x" + op.ToString("x4", CultureInfo.InvariantCulture) + ", estado " + p[3] + ")");
                return;
            }
            Initialized(op, p[3..]);
            return;
        }
        if (ev == 0x0f)
        {
            if (p.Length != 4) { ++_malformed; return; }
            _credits = p[1];
            ushort op = Read16(p, 2);
            if (op != _pending) return;
            _pending = 0;
            if (p[0] != 0)
            {
                if (op == 0x0401) { _inquiry = false; _nextInquiry = _now + 3000; }
                else if (op == 0x0803) SniffRefused(p[0]);
                else if (op is 0x0405 or 0x0419 or 0x0409 or 0x040a or 0x0406 or 0x0411 or 0x040b or 0x040c or 0x040d)
                {
                    // un comando de enlace puede fallar si el mando ya se rindió; no es un problema del adaptador
                    foreach (var r in _remotes) if (r.Handle == 0xffff) { r.Connecting = false; r.Incoming = false; }
                }
                else Fail("El adaptador rechazó el establecimiento de conexión");
            }
            return;
        }
        if (ev == 0x01) { _inquiry = false; _inquiryCancel = false; _nextInquiry = Math.Max(_nextInquiry, _now + 1000); return; }
        if (ev == 0x02 || ev == 0x22) { Inquiry(p, ev == 0x22); return; }
        if (ev == 0x07) { NameEvent(p); return; }
        if (ev == 0x03) { Connected(p); return; }
        if (ev == 0x04)
        {
            if (p.Length < 10) { ++_malformed; return; }
            if (!_ready) return; // aún iniciando: que el adaptador deje caducar la petición
            var a = BtAddr.Read(p);
            var r = ByAddress(a);
            uint cod = (uint)(p[6] | (p[7] << 8) | (p[8] << 16));
            // Algunos mandos (y cualquier mando emparejado con este adaptador desde otro programa) llaman
            // ellos al adaptador. Se acepta a un desconocido con clase de periférico; su nombre se comprueba
            // con el enlace ya abierto y el emparejamiento ocurre sobre ese enlace.
            if (!_closing && r == null && p[9] == 1 && (cod & 0x1f00) == 0x0500 && !_rejectedNames.ContainsKey(a) && HasRoom(null))
            {
                r = Adopt();
                if (r != null) { r.Address = a; r.ClassOfDevice = cod; }
            }
            bool room = HasRoom(r);
            var data = new List<byte>();
            a.AppendTo(data);
            if (!_closing && r != null && (IsWiiName(r.Name) || r.Name.Length == 0) && p[9] == 1 && room)
            {
                r.Incoming = true; r.Connecting = true; r.Progress = _now; CancelInquiry(); _nextInquiry = Math.Max(_nextInquiry, _now + 5000);
                data.Add(0); Command(0x0409, data);
            }
            else { data.Add((byte)(room ? 0x0f : 0x0d)); Command(0x040a, data); }
            return;
        }
        if (ev == 0x05)
        {
            if (p.Length != 4) { ++_malformed; return; }
            var r = ByHandle(Read16(p, 1));
            if (r != null)
            {
                if (p[0] != 0) { _status = "Falló la desconexión; el mando sigue conectado"; return; }
                Purge(r); ClearLink(r);
                if (p[3] == 0x15) _status = "Mando apagado; adaptador listo para reconectar";
                else if (p[3] == 0x14) _status = "El mando se apagó por falta de recursos; adaptador listo";
                else _status = "Mando desconectado; adaptador listo para reconectar";
            }
            else if (_resetAt != 0 && _staleLinks != 0 && --_staleLinks == 0) Reset();
            return;
        }
        if (ev == 0x13)
        {
            if (p.Length == 0 || p.Length != 1 + 4 * p[0]) { ++_malformed; return; }
            for (int i = 0; i < p[0]; ++i)
            {
                var r = ByHandle(Read16(p, 1 + i * 4));
                if (r == null) continue;
                uint n = Math.Min(r.Outstanding, Read16(p, 3 + i * 4));
                r.Outstanding -= n; _inflight -= Math.Min(_inflight, n);
            }
            return;
        }
        if (ev == 0x16 || ev == 0x17)
        {
            if (p.Length != 6 || ByAddress(BtAddr.Read(p)) == null) { ++_malformed; return; }
            var a = BtAddr.Read(p);
            var data = new List<byte>();
            a.AppendTo(data);
            if (ev == 0x16)
            {
                var r = ByAddress(a);
                var pin = r != null && r.AltPin ? a : _local;
                data.Add(6); pin.AppendTo(data);
                while (data.Count < 23) data.Add(0);
                Command(0x040d, data);
            }
            else if (_keys.TryGetValue(a, out var key)) { data.AddRange(key); Command(0x040b, data); }
            else Command(0x040c, data);
            return;
        }
        if (ev == 0x18)
        {
            if (p.Length != 23) { ++_malformed; return; }
            var a = BtAddr.Read(p);
            // solo claves de combinación (0 clásica, 4/5 P-192, 6 cambiada)
            if (ByAddress(a) != null && (p[22] == 0 || p[22] == 4 || p[22] == 5 || p[22] == 6)) { _keys[a] = p.Slice(6, 16).ToArray(); ++_bondRevision; }
            return;
        }
        if (ev == 0x14)
        {
            if (p.Length != 6) { ++_malformed; return; }
            var r = ByHandle((ushort)(Read16(p, 1) & 0xfff));
            if (r != null)
            {
                if (p[0] != 0) { Note(r, "no pudo cambiar de modo de enlace (estado HCI " + p[0] + ")"); return; }
                r.Mode = p[3]; r.SniffSlots = Read16(p, 4); ++_linkRevision;
                Note(r, "enlace en modo " + ModeName(r));
            }
            return;
        }
        if (ev == 0x06)
        {
            if (p.Length != 3) { ++_malformed; return; }
            var r = ByHandle(Read16(p, 1));
            if (r == null) return;
            r.Authenticating = false;
            if (p[0] != 0)
            {
                // El mando rechazó la clave guardada. Se conserva de momento (algunos mandos no oficiales
                // fallan de forma pasajera); solo se descarta cuando el mando reaparece en una búsqueda SYNC.
                if (r.Bonded || _keys.ContainsKey(r.Address))
                {
                    r.KeyRejected = true;
                    _status = "Un mando rechazó su clave de emparejamiento; si sigue fallando, empareja de nuevo con el botón rojo SYNC";
                }
                else r.AltPin = !r.AltPin; // emparejamiento nuevo fallido: probar la otra convención de PIN
                Disconnect(r);
            }
            else
            {
                r.Authenticated = true; r.Bonded = true; r.KeyRejected = false; ++_bondRevision;
                EnforceBondLimit(r);
                if (r.HeldId != 0 && r.Interrupt.Peer == 0)
                {
                    // el mando pidió su canal de datos mientras se autenticaba: se le contesta ahora
                    var accept = new List<byte>();
                    Put16(accept, r.Interrupt.Local); Put16(accept, r.HeldPeer); Put16(accept, 0); Put16(accept, 0);
                    SendSignal(r, 3, r.HeldId, accept);
                    r.Interrupt.Peer = r.HeldPeer; Configure(r, r.Interrupt);
                }
                r.HeldId = 0;
                if (!r.Incoming && r.Control.Peer == 0) OpenChannel(r, r.Control, 0x11);
                else if (!r.Incoming && r.Control.Ready && r.Interrupt.Peer == 0) OpenChannel(r, r.Interrupt, 0x13);
            }
        }
    }

    private void HandleAcl(ReadOnlySpan<byte> b)
    {
        if (b.Length < 4 || Read16(b, 2) != b.Length - 4) { ++_malformed; return; }
        var r = ByHandle((ushort)(Read16(b, 0) & 0xfff));
        if (r == null)
        {
            // Los datos y los eventos llegan por tuberías USB distintas: la primera petición L2CAP de un
            // mando puede adelantarse al evento de conexión completa. Se guarda un momento para entonces.
            _early.RemoveAll(e => _now - e.At >= 2000);
            if (_early.Count < 16) _early.Add(((ushort)(Read16(b, 0) & 0xfff), b.ToArray(), _now));
            return;
        }
        int flags = (Read16(b, 0) >> 12) & 3;
        if (flags == 0 || flags == 2) r.Assembly.Clear();
        else if (flags != 1 || r.Assembly.Count == 0) { ++_malformed; return; }
        if (r.Assembly.Count + b.Length - 4 > 2048) { r.Assembly.Clear(); ++_malformed; return; }
        r.Assembly.AddRange(b[4..].ToArray());
        if (r.Assembly.Count < 4) return;
        int expected = (r.Assembly[0] | (r.Assembly[1] << 8)) + 4;
        if (expected > 2048 || r.Assembly.Count > expected) { r.Assembly.Clear(); ++_malformed; return; }
        if (r.Assembly.Count < expected) return;
        var packet = r.Assembly.ToArray();
        r.Assembly.Clear();
        ushort cid = Read16(packet, 2);
        var payload = packet.AsSpan(4);
        r.Progress = _now;
        if (cid == 1) Signal(r, payload);
        else if (r.Ready && cid == r.Interrupt.Local && payload.Length >= 2 && payload.Length <= 23 && payload[0] == 0xa1)
        {
            if (r.Reports.Count >= 128) r.Reports.Dequeue();
            r.Reports.Enqueue(payload[1..].ToArray());
            ++r.ReportCount;
        }
    }

    private void Fail(string error)
    {
        _ready = false; _error = error; _status = error; _commands.Clear(); _acl.Clear();
    }

    private void Command(ushort op, List<byte> data) => Command(op, data.ToArray());

    private void Command(ushort op, params byte[] data)
    {
        if (_commands.Count >= 64 || data.Length > 255) { Fail("Cola de comandos Bluetooth llena"); return; }
        var b = new byte[3 + data.Length];
        b[0] = (byte)(op & 255); b[1] = (byte)(op >> 8); b[2] = (byte)data.Length;
        data.CopyTo(b, 3);
        _commands.Enqueue(b);
    }

    private void Reset() { _resetAt = 0; _staleLinks = 0; Command(0x0c03); }

    private void CancelInquiry()
    {
        if (_inquiry && !_inquiryCancel) { Command(0x0402); _inquiryCancel = true; }
    }

    private void Authenticate(Remote r)
    {
        if (r.Authenticating) return;
        r.Authenticating = true;
        var b = new List<byte>(); Put16(b, r.Handle); Command(0x0411, b);
    }

    private Remote? ByAddress(BtAddr a)
    {
        foreach (var r in _remotes) if (r.Address == a) return r;
        return null;
    }

    private Remote? ByHandle(ushort h)
    {
        if (h == 0xffff) return null;
        foreach (var r in _remotes) if (r.Handle == h) return r;
        return null;
    }

    private static bool Idle(Remote r) => r.Handle == 0xffff && !r.Connecting;

    // Cierto mientras se pueda iniciar o aceptar otro enlace sin pasar de los puestos de jugador.
    private bool HasRoom(Remote? self)
    {
        int links = _remotes.Count(c => !ReferenceEquals(c, self) && (c.Handle != 0xffff || (c.Connecting && (c.Incoming || IsWiiName(c.Name)))));
        return links < MaxRemotes;
    }

    // Entrada para un dispositivo visto por primera vez. Nunca desplaza a un mando guardado.
    private Remote? Adopt()
    {
        for (int i = 0; i < _remotes.Count; ++i)
        {
            if (!Idle(_remotes[i]) || _remotes[i].Bonded) continue;
            _keys.Remove(_remotes[i].Address);
            _remotes[i] = new Remote();
            return _remotes[i];
        }
        if (_remotes.Count >= MaxBonds + MaxRemotes) return null;
        var created = new Remote();
        _remotes.Add(created);
        return created;
    }

    // Un mando recién emparejado puede pasar el límite de guardados: se olvida el que lleva más sin usarse.
    private void EnforceBondLimit(Remote keep)
    {
        for (;;)
        {
            if (_remotes.Count(c => c.Bonded) <= MaxBonds) return;
            int oldest = -1;
            for (int i = 0; i < _remotes.Count; ++i)
            {
                var c = _remotes[i];
                if (!ReferenceEquals(c, keep) && c.Bonded && Idle(c) && (oldest < 0 || c.LastUsed < _remotes[oldest].LastUsed)) oldest = i;
            }
            if (oldest < 0) return;
            _keys.Remove(_remotes[oldest].Address); _seats.Remove(_remotes[oldest].Address);
            _remotes[oldest] = new Remote();
        }
    }

    // Los puestos siguen el orden de conexión: un mando recupera el puesto que tuvo antes en esta
    // ejecución si sigue libre; si no, el libre más bajo.
    private void RefreshSeats()
    {
        foreach (var r in _remotes) if (r.Seat >= 0 && !r.Ready) r.Seat = -1;
        foreach (var r in _remotes)
        {
            if (r.Seat >= 0 || !r.Ready) continue;
            var taken = new bool[MaxRemotes];
            foreach (var c in _remotes) if (c.Seat >= 0) taken[c.Seat] = true;
            int seat = -1;
            if (_seats.TryGetValue(r.Address, out var kept) && !taken[kept]) seat = kept;
            else for (int i = 0; i < MaxRemotes; ++i) if (!taken[i]) { seat = i; break; }
            if (seat < 0) continue;
            r.Seat = seat; _seats[r.Address] = seat;
            r.LastUsed = ++_useCounter; ++_bondRevision;
        }
    }

    private string SeatList()
    {
        var list = new List<string>();
        for (int i = 0; i < MaxRemotes; ++i)
            if (_remotes.Any(c => c.Seat == i)) list.Add((i + 1).ToString(CultureInfo.InvariantCulture));
        return string.Join(", ", list);
    }

    private static void ClearLink(Remote r)
    {
        r.Handle = 0xffff; r.Connecting = false; r.Control = new Channel(); r.Interrupt = new Channel();
        r.Authenticated = false; r.Authenticating = false;
        r.Incoming = false;
        r.Assembly.Clear(); r.Reports.Clear(); r.Outstanding = 0;
        r.Mode = 0; r.SniffSlots = 0; r.SniffTries = 0; r.SniffAt = 0;
        r.ReportCount = r.Rate = 0; r.RateSkip = 3;
        r.HeldId = 0; r.HeldPeer = 0;
    }

    private void Purge(Remote r)
    {
        _inflight -= Math.Min(_inflight, r.Outstanding);
        _acl.RemoveAll(b => (Read16(b, 0) & 0xfff) == r.Handle);
    }

    private static string ModeName(Remote r)
    {
        if (r.Mode != 2) return r.Mode == 0 ? "activo" : r.Mode == 1 ? "hold" : "park";
        uint tenths = r.SniffSlots * 625u / 100u;
        return "sniff " + (tenths / 10) + (tenths % 10 != 0 ? "," + (tenths % 10) : "") + " ms";
    }

    private void Note(Remote r, string text)
    {
        if (_notes.Count < 32) _notes.Add("mando " + (r.Seat >= 0 ? (r.Seat + 1).ToString(CultureInfo.InvariantCulture) : "?") + ": " + text);
    }

    private void SniffRefused(byte status)
    {
        var r = ByHandle(_linkCommandHandle);
        if (r != null) Note(r, "modo sniff rechazado (estado HCI " + status + "); el enlace sigue en modo " + ModeName(r));
        _linkCommandHandle = 0xffff;
    }

    // Lo que hace una Wii nada más conectar un mando: permitir sniff en el enlace y entrar en él con un
    // intervalo de 5 ms. El mando envía entonces hasta 200 informes por segundo en vez de 100.
    private void RequestSniff(Remote r)
    {
        ++r.SniffTries; r.SniffAt = _now + 2000;
        var policy = new List<byte>(); Put16(policy, r.Handle); Put16(policy, 0x0005);
        Command(0x080d, policy);
        var sniff = new List<byte>(); Put16(sniff, r.Handle);
        Put16(sniff, 8); Put16(sniff, 8);
        Put16(sniff, 1); Put16(sniff, 0);
        Command(0x0803, sniff);
    }

    private void UpdateRates(ulong now)
    {
        if (_rateAt == 0) { _rateAt = now + 1000; foreach (var r in _remotes) r.ReportCount = 0; return; }
        if (now < _rateAt) return;
        ulong elapsed = now - (_rateAt - 1000);
        _rateAt = now + 1000; ++_linkRevision;
        foreach (var r in _remotes)
        {
            uint count = r.ReportCount;
            r.ReportCount = 0;
            if (!r.Ready) continue;
            if (r.RateSkip != 0) { --r.RateSkip; continue; }
            r.Rate = (uint)((ulong)count * 1000 / elapsed);
        }
    }

    private void Disconnect(Remote r)
    {
        if (r.Handle == 0xffff) return;
        var b = new List<byte>(); Put16(b, r.Handle); b.Add(0x13); Command(0x0406, b);
        Purge(r); ClearLink(r);
    }

    private void Initialized(ushort op, ReadOnlySpan<byte> p)
    {
        if (op == 0x0c03) Command(0x1001);
        else if (op == 0x1001)
        {
            if (p.Length != 9) { Fail("Respuesta de versión HCI no válida"); return; }
            _hciVersion = p[1]; _manufacturer = Read16(p, 5); _subversion = Read16(p, 7);
            Command(0x1005);
        }
        else if (op == 0x1005)
        {
            if (p.Length != 8 || Read16(p, 1) < 27 || Read16(p, 4) == 0) { Fail("El adaptador no tiene búferes de Bluetooth clásico utilizables"); return; }
            _aclMtu = Math.Min(Read16(p, 1), (ushort)1021); _aclLimit = Math.Min(Read16(p, 4), (ushort)64);
            Command(0x1009);
        }
        else if (op == 0x1009)
        {
            if (p.Length != 7) { Fail("Respuesta de dirección HCI no válida"); return; }
            _local = BtAddr.Read(p, 1);
            ulong mask = 0;
            foreach (int e in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 14, 15, 16, 18, 19, 20, 22, 23, 24, 34, 47 }) mask |= 1UL << (e - 1);
            var b = new byte[8];
            for (int i = 0; i < 8; ++i) b[i] = (byte)(mask >> (i * 8));
            Command(0x0c01, b);
        }
        else if (op == 0x0c01) Command(0x0c20, 0);
        else if (op == 0x0c20) Command(0x0c45, 0);
        else if (op == 0x0c45) Command(0x0c1a, 3);
        else if (op == 0x0c1a)
        {
            _ready = true;
            _status = "Adaptador listo: pulsa un botón en un mando ya emparejado, o el botón rojo SYNC en uno nuevo";
            _nextInquiry = _now + (_keys.Count == 0 ? 0UL : 5000UL);
        }
        else if (op == 0x0402) { _inquiry = false; _inquiryCancel = false; }
    }

    private void Inquiry(ReadOnlySpan<byte> p, bool rssi)
    {
        if (p.Length == 0 || p.Length != 1 + 14 * p[0]) { ++_malformed; return; }
        for (int i = 0; i < p[0]; ++i)
        {
            var b = p.Slice(1 + i * 14, 14);
            int cod = rssi ? 8 : 9;
            ++_inquiryResults;
            uint seenClass = (uint)(b[cod] | (b[cod + 1] << 8) | (b[cod + 2] << 16));
            var a = BtAddr.Read(b);
            var r = ByAddress(a);
            if (_rejectedNames.TryGetValue(a, out var until) && _now < until) continue;
            if (r == null)
            {
                r = Adopt();
                if (r == null) { ++_capacityRejected; continue; }
                r.Address = a;
            }
            r.ClassOfDevice = seenClass;
            if (r.Handle != 0xffff || r.Connecting) continue;
            if (!HasRoom(r)) { ++_capacityRejected; continue; }
            r.Connecting = true; r.Progress = _now;
            CancelInquiry();
            var data = new List<byte>();
            a.AppendTo(data); data.Add(b[6]); data.Add(0);
            Put16(data, Read16(b, rssi ? 11 : 12) | 0x8000);
            Command(0x0419, data);
        }
    }

    private void NameEvent(ReadOnlySpan<byte> p)
    {
        if (p.Length < 8) { ++_malformed; return; }
        var r = ByAddress(BtAddr.Read(p, 1));
        if (r == null) return;
        bool onLink = r.Handle != 0xffff && r.Name.Length == 0; // desconocido que ya está conectado
        // Una reconexión puede adelantarse mientras la búsqueda aún resuelve el nombre.
        if (!onLink && (r.Incoming || r.Handle != 0xffff)) return;
        var raw = p[7..];
        int end = raw.IndexOf((byte)0);
        if (end < 0) end = raw.Length;
        string reported = Encoding.ASCII.GetString(raw[..end]);
        string name = p[0] != 0 ? "" : CanonicalWiiName(reported);
        if (onLink)
        {
            if (p[0] != 0 || name.Length == 0) { ++_nameRejected; _rejectedNames[r.Address] = _now + 60000; Disconnect(r); return; }
            ++_nameAccepted; r.Name = name; r.Progress = _now;
            Authenticate(r);
            return;
        }
        if (p[0] != 0 || name.Length == 0)
        {
            r.Connecting = false; ++_nameRejected;
            if (p[0] == 0 && _rejectedNameList.Length < 512)
            {
                var shown = new StringBuilder();
                foreach (char c in reported) shown.Append(c >= 0x20 && c < 0x7f && c != '|' && c != ']' ? c : '?');
                if (!("|" + _rejectedNameList).Contains("|" + shown + "|", StringComparison.Ordinal)) _rejectedNameList += shown + "|";
            }
            // Que el mismo dispositivo cercano que no es un mando no consuma todas las búsquedas.
            if (p[0] == 0 && (_rejectedNames.Count < 16 || _rejectedNames.ContainsKey(r.Address))) _rejectedNames[r.Address] = _now + 60000;
            return;
        }
        ++_nameAccepted;
        r.Name = name; r.Progress = _now;
        r.Incoming = false;
        if (r.KeyRejected)
        {
            // Reaparece tras rechazar nuestra clave: se olvida para que esta conexión empareje de cero.
            _keys.Remove(r.Address); r.Bonded = false; r.KeyRejected = false; ++_bondRevision;
        }
        var data = new List<byte>();
        r.Address.AppendTo(data); Put16(data, 0xcc18);
        data.AddRange(new byte[] { 1, 0, 0, 0, 1 });
        Command(0x0405, data);
    }

    private void Connected(ReadOnlySpan<byte> p)
    {
        if (p.Length != 11) { ++_malformed; return; }
        var r = ByAddress(BtAddr.Read(p, 3));
        if (r == null || !(IsWiiName(r.Name) || (r.Incoming && r.Name.Length == 0))) return;
        r.Connecting = false;
        if (p[0] != 0 || p[9] != 1) { _nextInquiry = _now + 5000; return; }
        int index = _remotes.IndexOf(r);
        r.Handle = (ushort)(Read16(p, 1) & 0xfff); r.Progress = _now;
        r.Control.Local = (ushort)(0x40 + index * 2);
        r.Interrupt.Local = (ushort)(r.Control.Local + 1);
        if (_closing) { var b = new List<byte>(); Put16(b, r.Handle); b.Add(0x13); Command(0x0406, b); return; }
        if (_early.Count != 0)
        {
            var mine = _early.Where(e => e.Handle == r.Handle && _now - e.At < 2000).Select(e => e.Data).ToList();
            _early.RemoveAll(e => e.Handle == r.Handle || _now - e.At >= 2000);
            foreach (var data in mine) HandleAcl(data);
        }
        if (r.Name.Length == 0)
        {
            // desconocido: comprobar el nombre por el enlace nuevo antes de emparejar
            var data = new List<byte>();
            r.Address.AppendTo(data); data.AddRange(new byte[] { 1, 0, 0, 0 });
            Command(0x0419, data);
            return;
        }
        Authenticate(r);
    }

    private bool Acl(Remote r, ushort cid, ReadOnlySpan<byte> data)
    {
        if (_aclMtu == 0 || data.Length > 1024) return false;
        int fragments = (data.Length + 4 + _aclMtu - 1) / _aclMtu;
        if (_acl.Count + fragments > 512) return false;
        var l2 = new byte[data.Length + 4];
        l2[0] = (byte)(data.Length & 255); l2[1] = (byte)(data.Length >> 8);
        l2[2] = (byte)(cid & 255); l2[3] = (byte)(cid >> 8);
        data.CopyTo(l2.AsSpan(4));
        for (int pos = 0; pos < l2.Length; pos += _aclMtu)
        {
            int n = Math.Min(_aclMtu, l2.Length - pos);
            var b = new byte[4 + n];
            int header = r.Handle | (pos != 0 ? 0x1000 : 0x2000);
            b[0] = (byte)(header & 255); b[1] = (byte)(header >> 8);
            b[2] = (byte)(n & 255); b[3] = (byte)(n >> 8);
            Array.Copy(l2, pos, b, 4, n);
            _acl.Add(b);
        }
        return true;
    }

    private byte NextId()
    {
        if (++_id == 0) ++_id;
        return _id;
    }

    private void SendSignal(Remote r, byte code, byte id, ReadOnlySpan<byte> data)
    {
        var b = new byte[4 + data.Length];
        b[0] = code; b[1] = id; b[2] = (byte)(data.Length & 255); b[3] = (byte)(data.Length >> 8);
        data.CopyTo(b.AsSpan(4));
        if (!Acl(r, 1, b)) Fail("Cola de señalización Bluetooth llena");
    }

    private void SendSignal(Remote r, byte code, byte id, List<byte> data) => SendSignal(r, code, id, data.ToArray());

    private void OpenChannel(Remote r, Channel c, ushort psm)
    {
        if (c.Peer != 0 || c.ConnectId != 0) return;
        c.ConnectId = NextId();
        var b = new List<byte>(); Put16(b, psm); Put16(b, c.Local);
        SendSignal(r, 2, c.ConnectId, b);
    }

    private void Configure(Remote r, Channel c)
    {
        if (c.ConfigId != 0 || c.OutboundConfigured) return;
        c.ConfigId = NextId();
        var b = new List<byte>(); Put16(b, c.Peer); Put16(b, 0);
        b.AddRange(new byte[] { 1, 2, 0xb9, 0 });
        SendSignal(r, 4, c.ConfigId, b);
    }

    private static Channel? ChannelByLocal(Remote r, ushort local)
    {
        return local == r.Control.Local ? r.Control : local == r.Interrupt.Local ? r.Interrupt : null;
    }

    private void Signal(Remote r, ReadOnlySpan<byte> p)
    {
        while (p.Length != 0)
        {
            if (p.Length < 4 || p[1] == 0 || Read16(p, 2) > p.Length - 4) { ++_malformed; return; }
            byte code = p[0], id = p[1];
            int size = Read16(p, 2);
            var data = p.Slice(4, size);
            p = p[(4 + size)..];
            if (code == 2 && data.Length == 4)
            {
                ushort psm = Read16(data, 0);
                var c = psm == 0x11 ? r.Control : psm == 0x13 ? r.Interrupt : null;
                ushort peer = Read16(data, 2);
                if (psm == 0x13 && !r.Authenticated && peer >= 0x40 && r.Interrupt.Peer == 0)
                {
                    // Los datos y los eventos llegan por tuberías USB distintas, así que esta petición puede
                    // adelantarse al aviso de que la autenticación terminó. En vez de rechazarla se retiene:
                    // se contesta al autenticar, y si la autenticación falla el enlace se corta igualmente.
                    r.HeldId = id; r.HeldPeer = peer;
                    continue;
                }
                bool valid = c != null && (psm != 0x13 || r.Authenticated) && peer >= 0x40 && (c.Peer == 0 || c.Peer == peer);
                var b = new List<byte>();
                Put16(b, valid ? c!.Local : 0); Put16(b, peer); Put16(b, valid ? 0 : 2); Put16(b, 0);
                SendSignal(r, 3, id, b);
                if (valid) { c!.Peer = peer; Configure(r, c); }
            }
            else if (code == 3 && data.Length == 8)
            {
                var c = ChannelByLocal(r, Read16(data, 2));
                if (c == null || id != c.ConnectId) continue;
                ushort result = Read16(data, 4);
                if (result == 1) continue;
                c.ConnectId = 0;
                if (result == 3) { r.Authenticated = false; Authenticate(r); continue; }
                if (result != 0 || Read16(data, 0) < 0x40) { Disconnect(r); return; }
                c.Peer = Read16(data, 0); Configure(r, c);
            }
            else if (code == 4 && data.Length >= 4)
            {
                var c = ChannelByLocal(r, Read16(data, 0));
                if (c == null || c.Peer == 0) continue;
                ushort flags = Read16(data, 2);
                var rejected = new List<byte>();
                bool malformed = false;
                for (int off = 4; off < data.Length;)
                {
                    if (data.Length - off < 2 || data[off + 1] > data.Length - off - 2) { malformed = true; break; }
                    int n = data[off + 1] + 2;
                    if ((data[off] & 0x7f) == 1 && data[off + 1] == 2)
                    {
                        if (Read16(data, off + 2) < 23) rejected.AddRange(data.Slice(off, n).ToArray());
                    }
                    else if ((data[off] & 0x80) == 0) rejected.AddRange(data.Slice(off, n).ToArray());
                    off += n;
                }
                if (malformed || (flags & ~1) != 0) { ++_malformed; continue; }
                var b = new List<byte>();
                Put16(b, c.Peer); Put16(b, flags & 1); Put16(b, rejected.Count == 0 ? 0 : 3);
                b.AddRange(rejected);
                SendSignal(r, 5, id, b);
                if (rejected.Count == 0 && flags == 0) c.InboundConfigured = true;
            }
            else if (code == 5 && data.Length >= 6)
            {
                var c = ChannelByLocal(r, Read16(data, 0));
                if (c == null || c.ConfigId != id) continue;
                if (Read16(data, 4) == 4) continue;
                if (Read16(data, 4) != 0) { Disconnect(r); return; }
                if ((Read16(data, 2) & 1) != 0) { c.ConfigId = 0; Configure(r, c); continue; }
                c.OutboundConfigured = true; c.ConfigId = 0;
            }
            else if (code == 6 && data.Length == 4)
            {
                SendSignal(r, 7, id, data); Disconnect(r); return;
            }
            else if (code == 8) SendSignal(r, 9, id, data);
            else if (code == 10)
            {
                if (data.Length != 2) { ++_malformed; continue; }
                var b = new List<byte>(data.ToArray());
                Put16(b, 1);
                SendSignal(r, 11, id, b);
            }
            else if (code != 1 && code != 7 && code != 9 && code != 11)
            {
                SendSignal(r, 1, id, new byte[] { 0, 0 });
            }
            if (!r.Incoming && r.Authenticated && r.Control.Ready && r.Interrupt.Peer == 0) OpenChannel(r, r.Interrupt, 0x13);
            if (r.Ready)
            {
                RefreshSeats();
                int count = _remotes.Count(x => x.Ready);
                _status = count + "/4 mandos conectados (jugador " + SeatList() + "); " +
                    (count == MaxRemotes ? "todos los puestos ocupados" : "el botón rojo SYNC añade otro mando");
            }
        }
    }
}
