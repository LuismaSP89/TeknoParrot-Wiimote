using System.Collections.Concurrent;
using TPWiimote.Bt;

namespace TPWiimote.Tests;

/// <summary>
/// Modelo físico independiente del código que se prueba: una pantalla 16:9 con la barra sensora encima,
/// un jugador a cierta distancia y una cámara estenopeica de 1024x768 en el mando. Convenciones del
/// hardware real: la coordenada X cruda crece hacia la derecha de la imagen, la Y hacia arriba, y el
/// eje X del acelerómetro apunta al lado izquierdo del mando.
/// </summary>
public sealed class AimModel
{
    public double ScreenWidth = 1.02, ScreenHeight = 0.574; // unas 46 pulgadas
    public double Distance = 2.2, EyeX = 0, EyeY = 0;
    public double BarOffset;          // 0 = barra justo encima de la pantalla
    public double BarY => ScreenHeight / 2 + 0.03 + BarOffset;
    public double BarHalf = 0.10;
    public double Focal = 1320;

    /// <summary>Los dos puntos sin redondear a píxeles, tras la última llamada a Compute.</summary>
    public (double X, double Y)[] Exact = new (double, double)[2];

    /// <summary>Lo que entregaría un rastreador perfecto: centro de la barra, en espejo y con la barra horizontal.</summary>
    public (float X, float Y) Ideal()
    {
        Compute(out _, out _, out _, out _);
        double ax = 1023 - Exact[0].X, ay = Exact[0].Y, bx = 1023 - Exact[1].X, by = Exact[1].Y;
        double line = -Math.Atan2(by - ay, bx - ax);
        // de los dos giros que dejan la barra horizontal, el más cercano al giro real del mando
        double roll = RollDeg * Math.PI / 180;
        double d = Math.IEEERemainder(line - roll, 2 * Math.PI);
        if (Math.Abs(d) > Math.PI / 2) line += Math.PI;
        double c = Math.Cos(line), s = Math.Sin(line), x = (ax + bx) / 2 - 511.5, y = (ay + by) / 2 - 383.5;
        return ((float)(c * x - s * y + 511.5), (float)(s * x + c * y + 383.5));
    }

    public double U = 0.5, V = 0.5;  // punto al que se apunta, 0..1 sobre la pantalla (puede salirse)
    public double RollDeg;            // giro de muñeca, positivo en sentido horario visto desde atrás

    public void Compute(out (int X, int Y, bool Visible)[] dots, out double gx, out double gy, out double gz)
    {
        double[] eye = { EyeX, EyeY, Distance };
        double[] aim = { (U - 0.5) * ScreenWidth, (0.5 - V) * ScreenHeight, 0 };
        var f = Norm(Sub(aim, eye));
        double[] up = { 0, 1, 0 };
        var r = Norm(Cross(f, up));
        var u = Cross(r, f);
        double t = RollDeg * Math.PI / 180, c = Math.Cos(t), s = Math.Sin(t);
        var r2 = Add(Mul(r, c), Mul(u, -s));
        var u2 = Add(Mul(u, c), Mul(r, s));
        dots = new (int, int, bool)[2];
        Exact = new (double, double)[2];
        for (int i = 0; i < 2; i++)
        {
            double[] led = { i == 0 ? -BarHalf : BarHalf, BarY, 0 };
            var v = Sub(led, eye);
            double depth = Dot(v, f);
            double x = 511.5 + Dot(v, r2) / depth * Focal, y = 383.5 + Dot(v, u2) / depth * Focal;
            int ix = (int)Math.Round(x), iy = (int)Math.Round(y);
            dots[i] = (ix, iy, depth > 0 && ix >= 0 && ix <= 1023 && iy >= 0 && iy <= 767);
            Exact[i] = (x, y);
        }
        // El acelerómetro mide la reacción a la gravedad (hacia arriba) sobre los ejes del mando:
        // X = lado izquierdo (-r2), Y = hacia atrás (-f), Z = cara de los botones (u2).
        gx = -Dot(up, r2); gy = -Dot(up, f); gz = Dot(up, u2);
    }

    private static double[] Sub(double[] a, double[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
    private static double[] Add(double[] a, double[] b) => new[] { a[0] + b[0], a[1] + b[1], a[2] + b[2] };
    private static double[] Mul(double[] a, double k) => new[] { a[0] * k, a[1] * k, a[2] * k };
    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    private static double[] Cross(double[] a, double[] b) => new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
    private static double[] Norm(double[] a) { double n = Math.Sqrt(Dot(a, a)); return Mul(a, 1 / n); }
}

/// <summary>Un mando de Wii simulado a nivel de L2CAP + HID.</summary>
public sealed class FakeWiimote
{
    public readonly BtAddr Address;
    public string Name = "Nintendo RVL-CNT-01";
    public byte[]? LinkKey;
    public bool Discoverable;          // con el botón SYNC pulsado
    public readonly AimModel Aim = new();
    public ushort Buttons;             // en el formato de TPWiimote.Wii.WiiButtons
    public bool BarHidden;

    // Lo que el anfitrión ha configurado
    public byte Leds;
    public bool Rumble, IrEnabled1, IrEnabled2, Streaming;
    public int RumbleStarts;           // veces que el motor ha arrancado
    public byte Mode;
    public int RegisterWrites, StatusRequests, ReportsSent;
    public readonly List<string> Trace = new();
    public readonly List<string> Signals = new(); // señalización L2CAP: ">" enviada, "<" recibida

    internal FakeAdapter? Adapter;
    internal ushort Handle = 0xffff;
    internal bool Authenticated, IncomingPending, InitiatedByRemote;
    private readonly ushort[] _hostCid = new ushort[2];
    private readonly bool[] _in = new bool[2], _out = new bool[2], _requested = new bool[2];
    private byte _id = 0x40;

    public bool Connected => Handle != 0xffff;
    public bool ChannelsOpen => Connected && _in[0] && _out[0] && _in[1] && _out[1];

    public FakeWiimote(string address, byte[]? key = null)
    {
        BtAddr.TryParse(address, out Address);
        LinkKey = key;
    }

    /// <summary>Pulsar un botón en un mando ya emparejado: llama él al adaptador.</summary>
    public void PressToReconnect() => Adapter!.IncomingConnection(this);

    internal void LinkUp(ushort handle, bool initiatedByRemote)
    {
        Handle = handle; InitiatedByRemote = initiatedByRemote; Authenticated = false; IncomingPending = false;
        Array.Clear(_hostCid); Array.Clear(_in); Array.Clear(_out); Array.Clear(_requested);
        Streaming = false; IrEnabled1 = IrEnabled2 = false; Leds = 0; Mode = 0;
        if (initiatedByRemote) RequestChannel(0);
    }

    internal void LinkDown()
    {
        Handle = 0xffff; Streaming = false; Authenticated = false; Leds = 0;
    }

    internal void OnAuthenticated()
    {
        Authenticated = true;
        MaybeOpenInterrupt();
    }

    private void RequestChannel(int index)
    {
        if (_requested[index]) return;
        _requested[index] = true;
        ushort psm = (ushort)(index == 0 ? 0x11 : 0x13);
        Signal(2, ++_id, new byte[] { (byte)psm, 0, (byte)(0x50 + index), 0 });
    }

    private void MaybeOpenInterrupt()
    {
        // un mando real no espera a que el anfitrión termine de autenticarlo
        if (InitiatedByRemote && _in[0] && _out[0]) RequestChannel(1);
    }

    private void Signal(byte code, byte id, byte[] data)
    {
        var b = new byte[4 + data.Length];
        b[0] = code; b[1] = id; b[2] = (byte)data.Length; b[3] = 0;
        data.CopyTo(b, 4);
        Signals.Add(">" + code);
        Adapter!.RemoteSends(this, 1, b);
    }

    internal void HostSends(ushort cid, byte[] p)
    {
        if (cid == 1)
        {
            int pos = 0;
            while (p.Length - pos >= 4)
            {
                byte code = p[pos], id = p[pos + 1];
                Signals.Add("<" + code);
                int size = p[pos + 2] | (p[pos + 3] << 8);
                var d = p.AsSpan(pos + 4, size).ToArray();
                pos += 4 + size;
                if (code == 2) // petición de canal del anfitrión
                {
                    int index = d[0] == 0x11 ? 0 : d[0] == 0x13 ? 1 : -1;
                    if (index < 0) { Signal(3, id, new byte[] { 0, 0, d[2], d[3], 2, 0, 0, 0 }); continue; }
                    _hostCid[index] = (ushort)(d[2] | (d[3] << 8));
                    Signal(3, id, new byte[] { (byte)(0x50 + index), 0, d[2], d[3], 0, 0, 0, 0 });
                    Signal(4, ++_id, new byte[] { d[2], d[3], 0, 0, 1, 2, 0xb9, 0 });
                }
                else if (code == 3) // respuesta a nuestra petición
                {
                    int index = (d[2] | (d[3] << 8)) - 0x50;
                    if (index is < 0 or > 1) continue;
                    int result = d[4] | (d[5] << 8);
                    if (result == 1) continue;
                    if (result != 0) { Trace.Add("canal " + index + " rechazado: " + result); continue; }
                    _hostCid[index] = (ushort)(d[0] | (d[1] << 8));
                    Signal(4, ++_id, new byte[] { d[0], d[1], 0, 0, 1, 2, 0xb9, 0 });
                }
                else if (code == 4) // el anfitrión configura su sentido
                {
                    int index = (d[0] | (d[1] << 8)) - 0x50;
                    if (index is < 0 or > 1) continue;
                    Signal(5, id, new byte[] { (byte)_hostCid[index], (byte)(_hostCid[index] >> 8), 0, 0, 0, 0 });
                    _in[index] = true;
                    MaybeOpenInterrupt();
                }
                else if (code == 5)
                {
                    int index = (d[0] | (d[1] << 8)) - 0x50;
                    if (index is < 0 or > 1) continue;
                    _out[index] = true;
                    MaybeOpenInterrupt();
                }
                else if (code == 6) Signal(7, id, d);
            }
            return;
        }
        if (cid != 0x51 || p.Length < 2 || p[0] != 0xa2) { Trace.Add("datos inesperados en el canal " + cid.ToString("x")); return; }
        byte report = p[1];
        bool rumble = (p[2] & 1) != 0;
        if (rumble && !Rumble) ++RumbleStarts;
        Rumble = rumble;
        switch (report)
        {
            case 0x10: break;
            case 0x11: Leds = (byte)(p[2] & 0xf0); break;
            case 0x12: Mode = p[3]; Streaming = true; break;
            case 0x13: IrEnabled1 = (p[2] & 4) != 0; break;
            case 0x1a: IrEnabled2 = (p[2] & 4) != 0; break;
            case 0x15:
                ++StatusRequests;
                Streaming = false; // un mando real deja de informar hasta que se le vuelve a fijar el modo
                Input(new byte[] { 0x20, (byte)Buttons, (byte)(Buttons >> 8), (byte)(Leds | (IrEnabled1 && IrEnabled2 ? 8 : 0)), 0, 0, 0xa0 });
                break;
            case 0x16:
                ++RegisterWrites;
                Input(new byte[] { 0x22, (byte)Buttons, (byte)(Buttons >> 8), 0x16, 0 });
                break;
            default: Trace.Add("informe de salida desconocido " + report.ToString("x2")); break;
        }
    }

    private void Input(byte[] report)
    {
        var b = new byte[report.Length + 1];
        b[0] = 0xa1;
        report.CopyTo(b, 1);
        Adapter!.RemoteSends(this, _hostCid[1], b);
    }

    /// <summary>Un informe 0x33 (botones + acelerómetro + cámara) con lo que "ve" el mando ahora.</summary>
    internal void Stream()
    {
        if (!ChannelsOpen || !Streaming || Mode != 0x33) return;
        Aim.Compute(out var dots, out var gx, out var gy, out var gz);
        int x = Math.Clamp((int)Math.Round(512 + gx * 104), 0, 1023), y = Math.Clamp((int)Math.Round(512 + gy * 104), 0, 1023), z = Math.Clamp((int)Math.Round(512 + gz * 104), 0, 1023);
        var r = new byte[19];
        r[0] = 0x33;
        r[1] = (byte)((Buttons & 0x1f) | ((x & 3) << 5));
        r[2] = (byte)(((Buttons >> 8) & 0x9f) | ((y & 2) << 4) | ((z & 2) << 5));
        r[3] = (byte)(x >> 2); r[4] = (byte)(y >> 2); r[5] = (byte)(z >> 2);
        bool camera = IrEnabled1 && IrEnabled2 && !BarHidden;
        for (int i = 0; i < 4; i++)
        {
            int o = 6 + i * 3;
            if (i < 2 && camera && dots[i].Visible)
            {
                r[o] = (byte)dots[i].X; r[o + 1] = (byte)dots[i].Y;
                r[o + 2] = (byte)(((dots[i].Y >> 8) << 6) | ((dots[i].X >> 8) << 4) | 3);
            }
            else r[o] = r[o + 1] = r[o + 2] = 0xff;
        }
        ++ReportsSent;
        Input(r);
    }
}

/// <summary>Un adaptador Bluetooth simulado a nivel de HCI, con sus mandos alrededor.</summary>
public sealed class FakeAdapter : IHciTransport
{
    public string Id => "057e:0305";
    public ushort Vid => 0x057e;
    public ushort Pid => 0x0305;
    public int EventPacketSize => 16;

    public readonly BtAddr Local;
    public readonly List<FakeWiimote> Remotes = new();
    public readonly List<ushort> Commands = new();
    public volatile bool Broken;   // simula que se desenchufa
    public int Opens;

    private readonly object _sync = new();
    private BlockingCollection<byte[]> _events = new(), _acl = new();
    private CancellationTokenSource _abort = new();
    private ushort _nextHandle = 0x0b;
    private bool _inquiry;
    private Thread? _streamer;
    private volatile bool _disposed;

    public FakeAdapter(string address) { BtAddr.TryParse(address, out Local); }

    public void Add(FakeWiimote remote) { remote.Adapter = this; lock (_sync) Remotes.Add(remote); }

    /// <summary>Como volver a enchufarlo: estado limpio y colas nuevas.</summary>
    public FakeAdapter Reopen()
    {
        lock (_sync)
        {
            _events = new(); _acl = new(); _abort = new(); _disposed = false; _inquiry = false; Broken = false;
            foreach (var r in Remotes) r.LinkDown();
            ++Opens;
        }
        _streamer = new Thread(StreamLoop) { IsBackground = true };
        _streamer.Start();
        return this;
    }

    private void StreamLoop()
    {
        var mine = _abort;
        while (!_disposed && !mine.IsCancellationRequested)
        {
            Thread.Sleep(5);
            lock (_sync) foreach (var r in Remotes) r.Stream();
        }
    }

    private void Emit(byte code, params byte[] p)
    {
        var e = new byte[2 + p.Length];
        e[0] = code; e[1] = (byte)p.Length;
        p.CopyTo(e, 2);
        // troceado como lo entrega el USB: paquetes de 16 bytes
        for (int pos = 0; pos < e.Length; pos += EventPacketSize) _events.Add(e.AsSpan(pos, Math.Min(EventPacketSize, e.Length - pos)).ToArray());
    }

    private void Complete(ushort op, params byte[] result)
    {
        var p = new byte[3 + result.Length];
        p[0] = 1; p[1] = (byte)op; p[2] = (byte)(op >> 8);
        result.CopyTo(p, 3);
        Emit(0x0e, p);
    }

    private void Status(ushort op, byte status = 0) => Emit(0x0f, status, 1, (byte)op, (byte)(op >> 8));

    private static byte[] Join(params object[] parts)
    {
        var list = new List<byte>();
        foreach (var part in parts)
        {
            if (part is byte b) list.Add(b);
            else if (part is int i) list.Add((byte)i);
            else if (part is ushort u) { list.Add((byte)u); list.Add((byte)(u >> 8)); }
            else if (part is BtAddr a) a.AppendTo(list);
            else if (part is byte[] bytes) list.AddRange(bytes);
        }
        return list.ToArray();
    }

    private FakeWiimote? ByAddress(BtAddr a) => Remotes.FirstOrDefault(r => r.Address == a);
    private FakeWiimote? ByHandle(int h) => Remotes.FirstOrDefault(r => r.Handle == (h & 0xfff));

    internal void IncomingConnection(FakeWiimote remote)
    {
        lock (_sync)
        {
            if (remote.Connected) return;
            remote.IncomingPending = true;
            Emit(0x04, Join(remote.Address, 0x04, 0x25, 0x00, 1));
        }
    }

    /// <summary>El mando se apaga (botón de encendido mantenido, o sin pilas).</summary>
    public void PowerOff(FakeWiimote remote)
    {
        lock (_sync)
        {
            if (!remote.Connected) return;
            ushort handle = remote.Handle;
            remote.LinkDown();
            Emit(0x05, Join(0, handle, 0x15));
        }
    }

    internal void RemoteSends(FakeWiimote remote, ushort cid, byte[] payload)
    {
        if (!remote.Connected) return;
        var b = new byte[8 + payload.Length];
        int header = remote.Handle | 0x2000;
        b[0] = (byte)header; b[1] = (byte)(header >> 8);
        b[2] = (byte)(payload.Length + 4); b[3] = (byte)((payload.Length + 4) >> 8);
        b[4] = (byte)payload.Length; b[5] = (byte)(payload.Length >> 8);
        b[6] = (byte)cid; b[7] = (byte)(cid >> 8);
        payload.CopyTo(b, 8);
        _acl.Add(b);
    }

    public bool SendCommand(byte[] data, out int error)
    {
        error = 0;
        if (Broken) { error = 31; return false; }
        lock (_sync)
        {
            ushort op = (ushort)(data[0] | (data[1] << 8));
            var p = data.AsSpan(3).ToArray();
            Commands.Add(op);
            switch (op)
            {
                case 0x0c03:
                    foreach (var r in Remotes) r.LinkDown();
                    _inquiry = false;
                    Complete(op, 0);
                    break;
                case 0x1001: Complete(op, 0, 6, 0x00, 0x10, 6, 0x0f, 0x00, 0x0e, 0x41); break;
                case 0x1005: Complete(op, 0, 0x53, 0x01, 64, 10, 0, 0, 0); break;
                case 0x1009: Complete(op, Join(0, Local)); break;
                case 0x0c01: case 0x0c20: case 0x0c45: case 0x0c1a: Complete(op, 0); break;
                case 0x0401:
                    Status(op);
                    _inquiry = true;
                    foreach (var r in Remotes)
                        if (r.Discoverable && !r.Connected) Emit(0x02, Join(1, r.Address, 1, 0, 0, 0x04, 0x25, 0x00, (ushort)0x1234));
                    break;
                case 0x0402:
                    Complete(op, (byte)(_inquiry ? 0 : 0x0c));
                    _inquiry = false;
                    break;
                case 0x0419:
                {
                    Status(op);
                    var a = BtAddr.Read(p);
                    var r = ByAddress(a);
                    var name = new byte[248];
                    if (r != null) System.Text.Encoding.ASCII.GetBytes(r.Name).CopyTo(name, 0);
                    Emit(0x07, Join((byte)(r != null ? 0 : 4), a, name));
                    break;
                }
                case 0x0405:
                {
                    Status(op);
                    var a = BtAddr.Read(p);
                    var r = ByAddress(a);
                    if (r != null && r.Discoverable && !r.Connected)
                    {
                        r.LinkUp(_nextHandle++, false);
                        Emit(0x03, Join(0, r.Handle, a, 1, 0));
                    }
                    else Emit(0x03, Join(4, (ushort)0, a, 1, 0));
                    break;
                }
                case 0x0409:
                {
                    Status(op);
                    var a = BtAddr.Read(p);
                    var r = ByAddress(a);
                    if (r != null && r.IncomingPending)
                    {
                        ushort handle = _nextHandle++;
                        Emit(0x03, Join(0, handle, a, 1, 0));
                        r.LinkUp(handle, true);
                    }
                    else Emit(0x03, Join(4, (ushort)0, a, 1, 0));
                    break;
                }
                case 0x040a:
                {
                    Status(op);
                    var a = BtAddr.Read(p);
                    var r = ByAddress(a);
                    if (r != null) r.IncomingPending = false;
                    Emit(0x03, Join(0x0d, (ushort)0, a, 1, 0));
                    break;
                }
                case 0x0411:
                {
                    Status(op);
                    var r = ByHandle(p[0] | (p[1] << 8));
                    if (r != null) Emit(0x17, Join(r.Address));
                    break;
                }
                case 0x040b:
                {
                    var a = BtAddr.Read(p);
                    Complete(op, Join(0, a));
                    var r = ByAddress(a);
                    if (r == null || !r.Connected) break;
                    bool ok = r.LinkKey != null && p.AsSpan(6, 16).SequenceEqual(r.LinkKey);
                    Emit(0x06, Join((byte)(ok ? 0 : 5), r.Handle));
                    if (ok) r.OnAuthenticated();
                    break;
                }
                case 0x040c:
                {
                    var a = BtAddr.Read(p);
                    Complete(op, Join(0, a));
                    Emit(0x16, Join(a));
                    break;
                }
                case 0x040d:
                {
                    var a = BtAddr.Read(p);
                    Complete(op, Join(0, a));
                    var r = ByAddress(a);
                    if (r == null || !r.Connected) break;
                    // con SYNC, el PIN es la dirección del anfitrión
                    bool ok = p[6] == 6 && p.AsSpan(7, 6).SequenceEqual(Local.ToArray());
                    if (ok)
                    {
                        r.LinkKey = new byte[16];
                        Random.Shared.NextBytes(r.LinkKey);
                        Emit(0x18, Join(a, r.LinkKey, 0));
                        Emit(0x06, Join(0, r.Handle));
                        r.OnAuthenticated();
                    }
                    else Emit(0x06, Join(5, r.Handle));
                    break;
                }
                case 0x0406:
                {
                    Status(op);
                    int handle = p[0] | (p[1] << 8);
                    var r = ByHandle(handle);
                    if (r != null)
                    {
                        r.LinkDown();
                        Emit(0x05, Join(0, (ushort)handle, 0x16));
                    }
                    break;
                }
                case 0x080d: Complete(op, 0, p[0], p[1]); break;
                case 0x0803:
                    Status(op);
                    if (ByHandle(p[0] | (p[1] << 8)) != null) Emit(0x14, 0, p[0], p[1], 2, p[2], p[3]);
                    break;
                default: Complete(op, 1); break;
            }
        }
        return true;
    }

    public bool SendAcl(byte[] data, out int error)
    {
        error = 0;
        if (Broken) { error = 31; return false; }
        lock (_sync)
        {
            int handle = (data[0] | (data[1] << 8)) & 0xfff;
            var r = ByHandle(handle);
            if (r != null)
            {
                ushort cid = (ushort)(data[6] | (data[7] << 8));
                r.HostSends(cid, data.AsSpan(8).ToArray());
            }
            Emit(0x13, 1, data[0], (byte)(data[1] & 0x0f), 1, 0);
        }
        return true;
    }

    private int Read(BlockingCollection<byte[]> queue, byte[] buffer, out int error)
    {
        error = 0;
        var abort = _abort;
        try
        {
            while (true)
            {
                if (Broken) { error = 31; return -1; }
                if (queue.TryTake(out var item, 50, abort.Token))
                {
                    item.CopyTo(buffer, 0);
                    return item.Length;
                }
            }
        }
        catch (OperationCanceledException) { error = 995; return -1; }
    }

    public int ReadEvent(byte[] buffer, out int error) => Read(_events, buffer, out error);
    public int ReadAcl(byte[] buffer, out int error) => Read(_acl, buffer, out error);
    public void Abort() => _abort.Cancel();
    public void Dispose() { _disposed = true; _abort.Cancel(); }
}
