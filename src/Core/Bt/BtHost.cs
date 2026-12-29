// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
// Adaptación a C# + WinUSB de src/input/api/Wiimote/usb/UsbBluetoothHost.cpp del fork LuismaSP89/Cemu.

using System.Globalization;

namespace TPWiimote.Bt;

/// <summary>Camino hasta el adaptador: comandos y eventos HCI, y datos ACL en los dos sentidos.</summary>
public interface IHciTransport : IDisposable
{
    string Id { get; }
    ushort Vid { get; }
    ushort Pid { get; }
    int EventPacketSize { get; }
    bool SendCommand(byte[] data, out int error);
    bool SendAcl(byte[] data, out int error);
    /// <summary>Lecturas bloqueantes: bytes leídos, o -1 si falla o se aborta.</summary>
    int ReadEvent(byte[] buffer, out int error);
    int ReadAcl(byte[] buffer, out int error);
    void Abort();
}

/// <summary>El adaptador real, por WinUSB.</summary>
public sealed class WinUsbTransport : IHciTransport
{
    private readonly WinUsbDevice _device;
    private readonly byte _eventIn, _aclIn, _aclOut;
    public string Id { get; }
    public ushort Vid { get; }
    public ushort Pid { get; }
    public int EventPacketSize { get; }

    private WinUsbTransport(WinUsbDevice device, UsbCandidate candidate, byte eventIn, byte aclIn, byte aclOut, int eventPacket)
    {
        _device = device; _eventIn = eventIn; _aclIn = aclIn; _aclOut = aclOut;
        Id = candidate.Id; Vid = candidate.Vid; Pid = candidate.Pid; EventPacketSize = eventPacket;
        _device.SetTimeout(0, 1000);
        _device.SetTimeout(_aclOut, 1000);
    }

    /// <summary>null si el dispositivo no tiene la forma de un adaptador Bluetooth clásico estándar.</summary>
    public static WinUsbTransport? Create(WinUsbDevice device, UsbCandidate candidate)
    {
        if (!device.IsBluetoothHci) return null;
        int events = 0, inputs = 0, outputs = 0, eventPacket = 16;
        byte eventIn = 0, aclIn = 0, aclOut = 0;
        foreach (var pipe in device.Pipes)
        {
            bool input = (pipe.Id & 0x80) != 0;
            if (pipe.Type == 3 && input) { eventIn = pipe.Id; eventPacket = pipe.MaxPacket; ++events; }
            else if (pipe.Type == 2 && input) { aclIn = pipe.Id; ++inputs; }
            else if (pipe.Type == 2 && !input) { aclOut = pipe.Id; ++outputs; }
            else return null;
        }
        if (events != 1 || inputs != 1 || outputs != 1) return null;
        return new WinUsbTransport(device, candidate, eventIn, aclIn, aclOut, eventPacket);
    }

    public bool SendCommand(byte[] data, out int error) => _device.ControlOut(0x20, 0, data, data.Length, out error);
    public bool SendAcl(byte[] data, out int error) => _device.Write(_aclOut, data, data.Length, out error);
    public int ReadEvent(byte[] buffer, out int error) => _device.Read(_eventIn, buffer, buffer.Length, out error);
    public int ReadAcl(byte[] buffer, out int error) => _device.Read(_aclIn, buffer, buffer.Length, out error);
    public void Abort() { _device.Abort(_eventIn); _device.Abort(_aclIn); }
    public void Dispose() => _device.Dispose();
}

public sealed class HostOptions
{
    public string Adapter = "auto";      // "auto" o VID:PID en hexadecimal, p. ej. 057e:0305
    public string DataDir = ".";         // donde se guardan los emparejamientos propios
    public List<string> CemuDirs = new();
    public List<string> DolphinInis = new();
}

/// <summary>
/// Dueño del adaptador Bluetooth dedicado: lo abre por WinUSB, mueve la sesión HCI y lo reabre solo si
/// el transporte se cae. Un hilo de trabajo y dos de lectura (eventos y datos).
/// </summary>
public sealed class BtHost
{
    private readonly HostOptions _options;
    private readonly object _lock = new();
    private readonly HciSession _session = new();
    private readonly AutoResetEvent _wake = new(false);
    private static readonly HashSet<string> NotBluetooth = new(StringComparer.OrdinalIgnoreCase);
    private Thread? _worker;
    private volatile bool _stop;
    private volatile bool _online;
    private string _status = "Bluetooth sin iniciar";
    private string _link = "";

    /// <summary>Se llama en el hilo de trabajo en cada vuelta, sin el cerrojo tomado.</summary>
    public Action? Pump;

    /// <summary>Solo para pruebas: sustituye al adaptador real. Devuelve null si "no está enchufado".</summary>
    public Func<IHciTransport?>? TransportOverride;

    public BtHost(HostOptions options) { _options = options; }

    public void Start()
    {
        if (_worker != null) return;
        _stop = false;
        _worker = new Thread(Run) { IsBackground = true, Name = "TPWiimote-Bluetooth" };
        _worker.Start();
    }

    /// <summary>Desconecta los mandos (se apagan) y suelta el adaptador.</summary>
    public void Stop()
    {
        _stop = true;
        _wake.Set();
        var worker = _worker;
        if (worker != null && worker != Thread.CurrentThread) worker.Join(5000);
        _worker = null;
    }

    public string Status { get { lock (_lock) return _status; } }
    public string LinkSummary { get { lock (_lock) return _link; } }
    public bool Online => _online;

    public void RequestSync()
    {
        lock (_lock) _session.RequestSync();
        _wake.Set();
    }

    public bool SyncActive { get { lock (_lock) return _session.SyncActive; } }

    /// <summary>Mandos listos, con su puesto de jugador (0..3).</summary>
    public List<(BtAddr Address, int Seat)> ReadyRemotes()
    {
        var list = new List<(BtAddr, int)>();
        lock (_lock)
        {
            if (!_online) return list;
            foreach (var r in _session.Remotes)
                if (r.Ready && r.Seat >= 0) list.Add((r.Address, r.Seat));
        }
        return list;
    }

    public int SavedRemotes { get { lock (_lock) return _session.Remotes.Count(r => r.Bonded); } }

    public byte[]? ReadReport(BtAddr address)
    {
        lock (_lock) return _online ? _session.ReadReport(address) : null;
    }

    public bool WriteReport(BtAddr address, byte[] report)
    {
        bool ok;
        lock (_lock) ok = _online && _session.WriteReport(address, report);
        if (ok) _wake.Set();
        return ok;
    }

    private void SetStatus(string text)
    {
        lock (_lock)
        {
            if (_status == text) return;
            _status = text;
        }
        Log.Info("Bluetooth: " + text);
    }

    private void Run()
    {
        uint failures = 0; // intentos seguidos en los que el adaptador no llegó a estar listo
        while (!_stop)
        {
            var connection = new Connection(this);
            bool opened = false;
            try { opened = connection.Open(); }
            catch (Exception ex) { SetStatus("Error al abrir el adaptador: " + ex.Message); }
            ulong openedAt = Clock.Ms;
            if (opened)
            {
                try
                {
                    while (!_stop && connection.Step()) SafePump();
                }
                catch (Exception ex) { Log.Info("Bluetooth: excepción en el bucle: " + ex); }
            }
            bool worked = connection.WasReady && Clock.Ms - openedAt >= 10000;
            try { connection.Close(); } catch (Exception ex) { Log.Info("Bluetooth: excepción al cerrar: " + ex.Message); }
            if (_stop) break;
            // Nunca quedarse cerrado tras un fallo: una sesión que funcionaba se reabre enseguida (los mandos
            // pierden el enlace y vuelven con cualquier botón); un adaptador que no arranca se reintenta más despacio.
            failures = worked || !opened ? 0 : failures + 1;
            int retry = worked ? 500 : failures < 10 ? 3000 : 30000;
            if (opened) Log.Info("Bluetooth: transporte perdido; se reabre el adaptador en " + retry + " ms (pulsa un botón en los mandos para reconectarlos)");
            ulong until = Clock.Ms + (ulong)retry;
            while (!_stop && Clock.Ms < until)
            {
                _wake.WaitOne(200);
                SafePump();
            }
        }
        SetStatus("Bluetooth detenido");
    }

    private void SafePump()
    {
        try { Pump?.Invoke(); }
        catch (Exception ex) { Log.Info("Excepción en el procesado de mandos: " + ex); }
    }

    private sealed class Connection
    {
        private readonly BtHost _host;
        private IHciTransport? _device;
        private Thread? _eventReader, _aclReader;
        private volatile bool _running, _failed;
        private string _failure = "";
        private readonly List<byte> _eventBytes = new(), _aclBytes = new();
        private bool _bondsLoaded, _bondsWritable, _identityLogged;
        private uint _bondRevision, _linkRevision;
        private string _bondPath = "";
        private ulong _nextDiscoveryLog;
        public bool WasReady;

        public Connection(BtHost host) { _host = host; }

        private void Fail(string reason)
        {
            if (!_failed) _failure = reason;
            _failed = true;
            _host._wake.Set();
        }

        public bool Open()
        {
            if (_host.TransportOverride != null)
            {
                _device = _host.TransportOverride();
                if (_device == null)
                {
                    _host.SetStatus("No hay ningún adaptador Bluetooth con driver WinUSB enchufado (el de Dolphin/Cemu). Enchúfalo y se detectará solo.");
                    return false;
                }
            }
            else if (!OpenWinUsb()) return false;
            _running = true;
            lock (_host._lock)
            {
                _host._session.Start(Clock.Ms);
                _host._online = true;
            }
            _eventReader = new Thread(() => ReadLoop(true)) { IsBackground = true, Name = "TPWiimote-HCI-eventos" };
            _aclReader = new Thread(() => ReadLoop(false)) { IsBackground = true, Name = "TPWiimote-HCI-datos" };
            _eventReader.Start(); _aclReader.Start();
            _host.SetStatus("Adaptador " + _device!.Id + " abierto; leyendo sus capacidades");
            return !_failed;
        }

        private bool OpenWinUsb()
        {
            var options = _host._options;
            var all = WinUsbDevice.Enumerate();
            List<UsbCandidate> wanted;
            bool auto = string.Equals(options.Adapter.Trim(), "auto", StringComparison.OrdinalIgnoreCase) || options.Adapter.Trim().Length == 0;
            if (auto)
            {
                wanted = all.Where(c => c.IsWinUsb && c.LooksBluetooth != false && !NotBluetooth.Contains(c.InstanceId))
                            .OrderByDescending(c => c.Vid == 0x057e && c.Pid == 0x0305).ToList();
                if (wanted.Count == 0)
                {
                    _host.SetStatus("No hay ningún adaptador Bluetooth con driver WinUSB enchufado (el de Dolphin/Cemu). Enchúfalo y se detectará solo.");
                    return false;
                }
            }
            else
            {
                var parts = options.Adapter.Trim().Split(':');
                if (parts.Length != 2 || !ushort.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var vid) ||
                    !ushort.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var pid))
                {
                    _host.SetStatus("Valor de 'adaptador' no válido en TPWiimote.ini; usa auto o VID:PID (p. ej. 057e:0305)");
                    return false;
                }
                wanted = all.Where(c => c.Vid == vid && c.Pid == pid).ToList();
                if (wanted.Count != 1)
                {
                    _host.SetStatus(wanted.Count == 0
                        ? "El adaptador " + options.Adapter + " no está enchufado"
                        : "Hay varios adaptadores " + options.Adapter + " enchufados; deja solo uno");
                    return false;
                }
            }
            string lastError = "";
            foreach (var candidate in wanted)
            {
                var device = WinUsbDevice.Open(candidate, out var error);
                if (device == null) { lastError = candidate.Id + ": " + error; continue; }
                var transport = WinUsbTransport.Create(device, candidate);
                if (transport == null)
                {
                    device.Dispose();
                    NotBluetooth.Add(candidate.InstanceId);
                    lastError = candidate.Id + ": no es un adaptador Bluetooth clásico estándar";
                    continue;
                }
                _device = transport;
                break;
            }
            if (_device != null) return true;
            _host.SetStatus(lastError.Length != 0
                ? "No se puede usar el adaptador (" + lastError + "). Si Dolphin o Cemu están abiertos con el passthrough, ciérralos."
                : "No hay ningún adaptador Bluetooth con driver WinUSB enchufado (el de Dolphin/Cemu). Enchúfalo y se detectará solo.");
            return false;
        }

        private void ReadLoop(bool events)
        {
            // Eventos: una lectura por paquete USB (como hace Linux), para que un evento cuyo tamaño sea
            // múltiplo exacto del paquete no se quede esperando al siguiente. Datos: lecturas grandes que
            // terminan con cada paquete corto, que es lo que envían los mandos.
            var device = _device!;
            int size = events ? Math.Clamp(device.EventPacketSize, 8, 256) : 4096;
            var buffer = new byte[size];
            while (_running)
            {
                int error;
                int read = events ? device.ReadEvent(buffer, out error) : device.ReadAcl(buffer, out error);
                if (!_running) break;
                if (read < 0)
                {
                    Fail((events ? "lectura de eventos HCI" : "lectura de datos") + ": error de Windows " + error);
                    break;
                }
                if (read > 0) Feed(events, buffer.AsSpan(0, read));
            }
        }

        private void Feed(bool events, ReadOnlySpan<byte> bytes)
        {
            var pending = events ? _eventBytes : _aclBytes;
            if (pending.Count + bytes.Length > 8192) { Fail(events ? "desbordamiento de eventos HCI" : "desbordamiento de datos"); return; }
            pending.AddRange(bytes.ToArray());
            int header = events ? 2 : 4;
            int used = 0;
            var all = pending.ToArray();
            lock (_host._lock)
            {
                while (all.Length - used >= header)
                {
                    var view = all.AsSpan(used);
                    int n = header + (events ? view[1] : HciSession.Read16(view, 2));
                    if (n > (events ? 257 : 2048)) { Fail(events ? "evento HCI demasiado grande" : "paquete de datos demasiado grande"); break; }
                    if (view.Length < n) break;
                    if (events)
                    {
                        var session = _host._session;
                        session.Event(view[..n]);
                        if (!_bondsLoaded && n >= 12 && view[0] == 0x0e && HciSession.Read16(view, 3) == 0x1009 && view[5] == 0) LoadBonds();
                        if (!_identityLogged && n >= 14 && view[0] == 0x0e && HciSession.Read16(view, 3) == 0x1001 && view[5] == 0)
                        {
                            _identityLogged = true;
                            Log.Info("Bluetooth: adaptador HCI versión " + session.HciVersion + ", fabricante " + session.Manufacturer +
                                ", subversión LMP 0x" + session.Subversion.ToString("x4", CultureInfo.InvariantCulture));
                        }
                    }
                    else _host._session.AclInput(view[..n]);
                    used += n;
                }
            }
            pending.RemoveRange(0, used);
            _host._wake.Set();
        }

        // Con el cerrojo tomado, nada más conocer la dirección del adaptador.
        private void LoadBonds()
        {
            _bondsLoaded = true;
            var options = _host._options;
            var local = _host._session.LocalAddress;
            _bondPath = Path.Combine(options.DataDir, Bonds.FileName("emparejamientos-", local));
            var notes = new List<string>();
            var bonds = Bonds.LoadMerged(_bondPath, local, _device!.Vid, _device.Pid, options.CemuDirs, options.DolphinInis, notes);
            _bondsWritable = bonds != null && _host._session.RestoreBonds(bonds);
            Log.Info("Bluetooth: dirección del adaptador " + local + "; " + (_bondsWritable
                ? "mandos emparejados conocidos: " + bonds!.Count
                : "no se pudo leer el fichero de emparejamientos; se usará solo el emparejamiento de esta sesión"));
            foreach (var note in notes) Log.Info("Bluetooth: " + note);
            if (_bondsWritable && notes.Count != 0) Bonds.Save(_bondPath, local, bonds!);
        }

        public bool Step()
        {
            byte[]? command = null, acl = null;
            List<Bond>? newBonds = null;
            BtAddr hostAddress = default;
            string status, discovery = "";
            List<string> notes;
            lock (_host._lock)
            {
                var session = _host._session;
                session.Tick(Clock.Ms);
                if (_linkRevision != session.LinkRevision)
                {
                    _linkRevision = session.LinkRevision;
                    _host._link = session.LinkSummary();
                }
                notes = session.TakeNotes();
                status = session.Status;
                WasReady |= session.Ready;
                if (session.Error.Length != 0) { status = session.Error; _failed = true; }
                if (!_failed) command = session.TakeCommand();
                if (!_failed && command == null) acl = session.TakeAcl();
                if (_bondsWritable && _bondRevision != session.BondRevision)
                {
                    _bondRevision = session.BondRevision; hostAddress = session.LocalAddress;
                    var bonds = session.Bonds();
                    if (bonds.Count != 0) newBonds = bonds;
                }
                if (Log.Verbose && Clock.Ms >= _nextDiscoveryLog)
                {
                    _nextDiscoveryLog = Clock.Ms + 10000;
                    discovery = session.DiscoverySummary();
                }
            }
            foreach (var note in notes) Log.Info("Bluetooth: " + note);
            if (discovery.Length != 0) Log.Debug("Bluetooth: " + discovery);
            if (newBonds != null && !Bonds.Save(_bondPath, hostAddress, newBonds)) Log.Info("Bluetooth: no se pudieron guardar los emparejamientos (la sesión actual sigue funcionando)");
            _host.SetStatus(status);
            if (_failed) return Failed();
            if (command != null)
            {
                if (!_device!.SendCommand(command, out var error)) Fail("comando HCI: error de Windows " + error);
            }
            else if (acl != null)
            {
                if (!_device!.SendAcl(acl, out var error)) Fail("envío de datos: error de Windows " + error);
            }
            else _host._wake.WaitOne(2);
            return !_failed || Failed();
        }

        private bool Failed()
        {
            string error;
            lock (_host._lock)
            {
                if (_host._session.Error.Length == 0) _host._session.TransportFailed(_failure);
                error = _host._session.Error;
            }
            _host.SetStatus(error);
            return false;
        }

        public void Close()
        {
            lock (_host._lock) { _host._online = false; _host._link = ""; }
            if (_running && !_failed)
            {
                lock (_host._lock) _host._session.BeginShutdown();
                ulong deadline = Clock.Ms + 750;
                while (Clock.Ms < deadline)
                {
                    bool pending;
                    lock (_host._lock) pending = _host._session.ShutdownPending;
                    if (!pending || !ShutdownStep()) break;
                }
            }
            _running = false;
            if (_device != null)
            {
                _device.Abort();
                _eventReader?.Join(1500);
                _aclReader?.Join(1500);
                _device.Dispose();
                _device = null;
            }
        }

        // Como Step, pero solo vacía la cola de comandos de desconexión.
        private bool ShutdownStep()
        {
            byte[]? command;
            lock (_host._lock)
            {
                _host._session.Tick(Clock.Ms);
                if (_host._session.Error.Length != 0) return false;
                command = _host._session.TakeCommand();
            }
            if (command != null) return _device!.SendCommand(command, out _);
            _host._wake.WaitOne(2);
            return !_failed;
        }
    }
}
