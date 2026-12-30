using TPWiimote.Bt;

namespace TPWiimote.Wii;

[Flags]
public enum WiiButtons : ushort
{
    None = 0,
    Left = 0x0001, Right = 0x0002, Down = 0x0004, Up = 0x0008, Plus = 0x0010,
    Two = 0x0100, One = 0x0200, B = 0x0400, A = 0x0800, Minus = 0x1000, Home = 0x8000,
}

public sealed class WiimoteSettings
{
    public int IrSensitivity = 3;          // 1..5, como el ajuste de sensibilidad de la Wii
    public float ShakeThresholdG = 2.2f;   // aceleración a partir de la cual cuenta como "agitar"
    public float Smoothing = 1f;
    public bool BarAbove = true;
    public PointerWindow?[] Windows = new PointerWindow?[4]; // calibración por jugador
    public PointerWindow? Window;                            // calibración común
    public float OffscreenMargin = 0.04f;  // cuánto hay que salirse del borde para contar como fuera de pantalla
    public int OffscreenDelayMs = 120;     // sin ver la barra este tiempo = fuera de pantalla

    public PointerWindow WindowFor(int seat)
    {
        if (seat >= 0 && seat < 4 && Windows[seat] is { Valid: true } own) return own;
        if (Window is { Valid: true } common) return common;
        return PointerWindow.Default(BarAbove);
    }
}

/// <summary>Un mando conectado: lo configura (LED, cámara infrarroja, modo de informes) e interpreta lo que envía.</summary>
public sealed class Wiimote
{
    public readonly BtAddr Address;
    public int Seat;
    private readonly WiimoteSettings _settings;
    private readonly Queue<byte[]> _output = new();
    private ulong _nextSend, _lastData, _lastStatusRequest, _initAt, _rumbleUntil, _shakeUntil, _lastSeenBar;
    private bool _rumble, _initQueued;
    private ulong _patternStart, _patternUntil, _patternOn = 50, _patternOff = 70;
    private int _initCount;
    private double _lastPointerTime;
    private readonly PointerTracker _tracker = new();
    private readonly PointerFilter _filter = new();

    // Estado para quien lo consume
    public WiiButtons Buttons;
    public float Gx, Gy, Gz;
    public readonly IrDot[] Dots = new IrDot[4];
    public int VisibleDots;
    public int Battery = -1;          // porcentaje aproximado, -1 si aún no se sabe
    public bool BatteryLow;
    public bool HasData;              // ya llegan informes con botones y cámara
    public long Reports;
    public bool PointerValid;         // hay posición (aunque sea la última conocida)
    public float PointerX = 0.5f, PointerY = 0.5f; // 0..1 sobre la pantalla, recortado
    public float CameraX, CameraY;    // punto en la imagen de la cámara, para calibrar
    public bool CameraVisible;        // la cámara ve la barra ahora mismo
    public bool Offscreen;            // apuntando fuera de la pantalla
    public bool Shake;                // sacudida reciente

    public Wiimote(BtAddr address, int seat, WiimoteSettings settings)
    {
        Address = address; Seat = seat; _settings = settings;
        _filter.Strength = settings.Smoothing;
        QueueInit(Clock.Ms);
    }

    private void QueueInit(ulong now)
    {
        _output.Clear();
        _initAt = now; _initQueued = true; ++_initCount;
        _output.Enqueue(new byte[] { 0x11, (byte)(0x10 << Math.Clamp(Seat, 0, 3)) });
        _output.Enqueue(new byte[] { 0x15, 0x00 });
        _output.Enqueue(new byte[] { 0x13, 0x04 });
        _output.Enqueue(new byte[] { 0x1a, 0x04 });
        _output.Enqueue(WriteRegister(0xb00030, 0x08));
        var (block1, block2) = Sensitivity(_settings.IrSensitivity);
        _output.Enqueue(WriteRegister(0xb00000, block1));
        _output.Enqueue(WriteRegister(0xb0001a, block2));
        _output.Enqueue(WriteRegister(0xb00033, 0x03)); // modo extendido: 4 puntos con tamaño
        _output.Enqueue(WriteRegister(0xb00030, 0x08));
        _output.Enqueue(new byte[] { 0x12, 0x04, 0x33 }); // informes continuos: botones + acelerómetro + cámara
    }

    private static (byte[], byte[]) Sensitivity(int level) => level switch
    {
        1 => (new byte[] { 0x02, 0x00, 0x00, 0x71, 0x01, 0x00, 0x64, 0x00, 0xfe }, new byte[] { 0xfd, 0x05 }),
        2 => (new byte[] { 0x02, 0x00, 0x00, 0x71, 0x01, 0x00, 0x96, 0x00, 0xb4 }, new byte[] { 0xb3, 0x04 }),
        4 => (new byte[] { 0x02, 0x00, 0x00, 0x71, 0x01, 0x00, 0xc8, 0x00, 0x36 }, new byte[] { 0x35, 0x03 }),
        5 => (new byte[] { 0x07, 0x00, 0x00, 0x71, 0x01, 0x00, 0x72, 0x00, 0x20 }, new byte[] { 0x1f, 0x03 }),
        _ => (new byte[] { 0x02, 0x00, 0x00, 0x71, 0x01, 0x00, 0xaa, 0x00, 0x64 }, new byte[] { 0x63, 0x03 }),
    };

    private static byte[] WriteRegister(int address, params byte[] data)
    {
        var packet = new byte[22];
        packet[0] = 0x16;
        packet[1] = 0x04; // espacio de registros
        packet[2] = (byte)(address >> 16); packet[3] = (byte)(address >> 8); packet[4] = (byte)address;
        packet[5] = (byte)data.Length;
        data.CopyTo(packet, 6);
        return packet;
    }

    public void SetSeat(int seat)
    {
        if (seat == Seat) return;
        Seat = seat;
        _output.Enqueue(new byte[] { 0x11, (byte)(0x10 << Math.Clamp(Seat, 0, 3)) });
    }

    public void Rumble(int milliseconds)
    {
        if (milliseconds > 0) _rumbleUntil = Clock.Ms + (ulong)milliseconds;
    }

    /// <summary>
    /// Vibración a ráfagas (onMs encendida, offMs apagada; offMs = 0 es continua) durante forMs más.
    /// Quien la pide tiene que repetir la llamada mientras la quiera: si deja de hacerlo (el juego se
    /// cierra, el mando se queda sin dueño...) se apaga sola, y nunca se queda un mando vibrando.
    /// </summary>
    public void RumblePattern(int onMs, int offMs, int forMs)
    {
        ulong now = Clock.Ms;
        if (now >= _patternUntil)
        {
            _patternStart = now;
            _patternOn = (ulong)Math.Clamp(onMs, 10, 2000);
            _patternOff = (ulong)Math.Clamp(offMs, 0, 5000);
            // un toque corto del gatillo da, al menos, un pulso entero
            if (_rumbleUntil < now + _patternOn) _rumbleUntil = now + _patternOn;
        }
        _patternUntil = now + (ulong)Math.Max(forMs, 1);
    }

    public void StopRumblePattern() => _patternUntil = 0;

    /// <summary>Envía lo pendiente y vigila que el mando siga mandando datos.</summary>
    public void Tick(ulong now, BtHost host)
    {
        bool wantRumble = now < _rumbleUntil ||
            (now < _patternUntil && (_patternOff == 0 || (now - _patternStart) % (_patternOn + _patternOff) < _patternOn));
        if (wantRumble != _rumble)
        {
            _rumble = wantRumble;
            host.WriteReport(Address, new byte[] { 0x10, (byte)(_rumble ? 1 : 0) });
        }
        if (_output.Count != 0)
        {
            if (now < _nextSend) return;
            var report = _output.Dequeue();
            if (_rumble) report[1] |= 1;
            host.WriteReport(Address, report);
            // la cámara necesita un respiro entre escrituras de registro
            _nextSend = now + (ulong)(report[0] == 0x16 || report[0] == 0x13 || report[0] == 0x1a ? 60 : 15);
            if (_output.Count == 0) { _initQueued = false; _lastData = now; }
            return;
        }
        // Sin datos: el mando deja de informar cuando se enchufa/desenchufa un accesorio o si se perdió
        // el modo. Primero se repite el modo; si no basta, se configura todo otra vez.
        if (now - _lastData > 1000)
        {
            _lastData = now;
            if (now - _initAt > 4000 && _initCount < 50) QueueInit(now);
            else _output.Enqueue(new byte[] { 0x12, 0x04, 0x33 });
            return;
        }
        if (now - _lastStatusRequest > 60000)
        {
            _lastStatusRequest = now;
            _output.Enqueue(new byte[] { 0x15, 0x00 }); // nivel de pila
        }
    }

    public void OnReport(byte[] r, ulong now)
    {
        if (r.Length < 3) return;
        ++Reports;
        byte id = r[0];
        if (id == 0x20 && r.Length >= 7)
        {
            ParseButtons(r[1], r[2]);
            BatteryLow = (r[3] & 0x01) != 0;
            Battery = Math.Clamp(r[6] * 100 / 200, 0, 100);
            _lastStatusRequest = now;
            if (!_initQueued)
            {
                // Un informe de estado detiene los informes de datos hasta que se vuelve a fijar el modo.
                bool irOn = (r[3] & 0x08) != 0;
                byte leds = (byte)(r[3] & 0xf0), expected = (byte)(0x10 << Math.Clamp(Seat, 0, 3));
                if (!irOn) QueueInit(now);
                else
                {
                    if (leds != expected) _output.Enqueue(new byte[] { 0x11, expected });
                    _output.Enqueue(new byte[] { 0x12, 0x04, 0x33 });
                }
            }
            return;
        }
        if (id == 0x22 || id == 0x21)
        {
            if (r.Length >= 3) ParseButtons(r[1], r[2]);
            return;
        }
        if (id < 0x30 || id > 0x37) return;
        ParseButtons(r[1], r[2]);
        _lastData = now;
        if (id != 0x33 || r.Length < 18) return;
        HasData = true;

        int x10 = (r[3] << 2) | ((r[1] >> 5) & 3);
        int y10 = (r[4] << 2) | ((r[2] >> 4) & 2);
        int z10 = (r[5] << 2) | ((r[2] >> 5) & 2);
        Gx = (x10 - 512) / 104f; Gy = (y10 - 512) / 104f; Gz = (z10 - 512) / 104f;
        float magnitude = MathF.Sqrt(Gx * Gx + Gy * Gy + Gz * Gz);
        if (magnitude > _settings.ShakeThresholdG) _shakeUntil = now + 200;
        Shake = now < _shakeUntil;

        VisibleDots = 0;
        for (int i = 0; i < 4; i++)
        {
            int o = 6 + i * 3;
            int x = r[o] | ((r[o + 2] & 0x30) << 4);
            int y = r[o + 1] | ((r[o + 2] & 0xc0) << 2);
            bool visible = !(r[o] == 0xff && r[o + 1] == 0xff && r[o + 2] == 0xff) && y < 768;
            Dots[i] = new IrDot { X = x, Y = y, Size = r[o + 2] & 0x0f, Visible = visible };
            if (visible) VisibleDots++;
        }
        UpdatePointer(now);
    }

    private void ParseButtons(byte first, byte second)
    {
        Buttons = (WiiButtons)(((second & 0x9f) << 8) | (first & 0x1f));
    }

    private void UpdatePointer(ulong now)
    {
        double time = Clock.Seconds;
        float elapsed = (float)(time - _lastPointerTime);
        _lastPointerTime = time;
        CameraVisible = _tracker.Update(Dots, Gx, Gy, Gz, out var camX, out var camY);
        if (!CameraVisible)
        {
            // Sin barra a la vista: se conserva la última posición y, pasado un momento, cuenta como
            // apuntar fuera de la pantalla.
            if (now - _lastSeenBar > (ulong)_settings.OffscreenDelayMs)
            {
                Offscreen = true;
                _tracker.Reset();
                _filter.Reset();
            }
            return;
        }
        _lastSeenBar = now;
        CameraX = camX; CameraY = camY;
        var window = _settings.WindowFor(Seat);
        window.Map(camX, camY, out var x, out var y);
        _filter.Update(ref x, ref y, elapsed);
        float margin = _settings.OffscreenMargin;
        Offscreen = x < -margin || x > 1 + margin || y < -margin || y > 1 + margin;
        PointerX = Math.Clamp(x, 0f, 1f);
        PointerY = Math.Clamp(y, 0f, 1f);
        PointerValid = true;
    }
}

/// <summary>Mantiene un <see cref="Wiimote"/> por cada mando listo en el host y les pasa sus informes.</summary>
public sealed class WiimoteManager
{
    private readonly BtHost _host;
    private readonly Dictionary<BtAddr, Wiimote> _remotes = new();
    public WiimoteSettings Settings;

    /// <summary>Tras procesar los informes nuevos de un mando. En el hilo del host.</summary>
    public Action<Wiimote>? Updated;
    public Action<Wiimote>? Connected;
    public Action<Wiimote>? Disconnected;
    /// <summary>Una vez por vuelta, haya o no mandos.</summary>
    public Action? Idle;

    public WiimoteManager(BtHost host, WiimoteSettings settings)
    {
        _host = host; Settings = settings;
        host.Pump = Pump;
    }

    /// <summary>Copia de la lista de mandos, ordenada por jugador. Solo desde el hilo del host o con cuidado.</summary>
    public List<Wiimote> Snapshot()
    {
        lock (_remotes) return _remotes.Values.OrderBy(w => w.Seat).ToList();
    }

    private void Pump()
    {
        ulong now = Clock.Ms;
        var ready = _host.ReadyRemotes();
        List<Wiimote>? gone = null;
        lock (_remotes)
        {
            foreach (var w in _remotes.Values)
                if (!ready.Any(r => r.Address == w.Address)) (gone ??= new List<Wiimote>()).Add(w);
            if (gone != null) foreach (var w in gone) _remotes.Remove(w.Address);
        }
        if (gone != null)
            foreach (var w in gone)
            {
                Log.Info("Mando del jugador " + (w.Seat + 1) + " (" + w.Address + ") desconectado" +
                         (w.Battery < 0 ? "" : "; última lectura de pilas: " + w.Battery + " %" + (w.BatteryLow ? " (el mando las da por bajas)" : "")));
                Disconnected?.Invoke(w);
            }
        foreach (var (address, seat) in ready)
        {
            Wiimote? w;
            bool created = false;
            lock (_remotes)
            {
                if (!_remotes.TryGetValue(address, out w))
                {
                    w = new Wiimote(address, seat, Settings);
                    _remotes[address] = w;
                    created = true;
                }
            }
            if (created)
            {
                Log.Info("Mando " + address + " conectado como jugador " + (seat + 1));
                Connected?.Invoke(w);
            }
            w.SetSeat(seat);
            bool any = false;
            for (int i = 0; i < 64; i++)
            {
                var report = _host.ReadReport(address);
                if (report == null || report.Length == 0) break;
                w.OnReport(report, now);
                any = true;
            }
            w.Tick(now, _host);
            if (any) Updated?.Invoke(w);
        }
        Idle?.Invoke();
    }
}
