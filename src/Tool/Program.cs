using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using TPWiimote.Bt;
using TPWiimote.Wii;

namespace TPWiimote.Tool;

/// <summary>
/// Herramienta de consola: comprueba el adaptador y los mandos sin abrir TeknoParrot, empareja mandos
/// nuevos y calibra el puntero. Usa el mismo TPWiimote.ini que el enganche.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        string command = "probar";
        double seconds = 0;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].TrimStart('-', '/').ToLowerInvariant();
            if (a == "segundos" && i + 1 < args.Length) double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);
            else command = a;
        }
        switch (command)
        {
            case "adaptadores": return Adapters();
            case "probar": case "prueba": return new Live(false, seconds).Run();
            case "calibrar": return new Live(true, seconds).Run();
            default:
                Console.WriteLine("TPWiimote: mandos de Wii como pistolas en TeknoParrot");
                Console.WriteLine();
                Console.WriteLine("  TPWiimote.exe              Prueba en vivo del adaptador y los mandos");
                Console.WriteLine("  TPWiimote.exe calibrar     Calibra el puntero (las cuatro esquinas de la pantalla)");
                Console.WriteLine("  TPWiimote.exe adaptadores  Lista los dispositivos USB con driver WinUSB");
                Console.WriteLine();
                Console.WriteLine("Para jugar, abre TeknoParrot con TeknoParrotWiimote.exe.");
                return command is "ayuda" or "help" or "?" or "h" ? 0 : 1;
        }
    }

    private static int Adapters()
    {
        var all = WinUsbDevice.Enumerate();
        var winusb = all.Where(c => c.IsWinUsb).ToList();
        Console.WriteLine("Dispositivos USB con driver WinUSB: " + winusb.Count);
        bool usable = false;
        foreach (var c in winusb)
        {
            Console.WriteLine();
            Console.WriteLine("  " + c.Id + "   " + c.InstanceId);
            if (c.LooksBluetooth == false) { Console.WriteLine("    No es un adaptador Bluetooth (no se toca)."); continue; }
            using var device = WinUsbDevice.Open(c, out var error);
            if (device == null) { Console.WriteLine("    No se puede abrir: " + error + " (¿lo está usando Dolphin, Cemu o TeknoParrot?)"); continue; }
            Console.WriteLine("    Clase " + device.DeviceClass.ToString("x2") + "/" + device.DeviceSubClass.ToString("x2") + "/" + device.DeviceProtocol.ToString("x2") +
                ", interfaz " + device.InterfaceNumber + " clase " + device.InterfaceClass.ToString("x2") + "/" + device.InterfaceSubClass.ToString("x2") + "/" + device.InterfaceProtocol.ToString("x2") +
                ", " + device.Pipes.Count + " extremos");
            if (device.IsBluetoothHci) { usable = true; Console.WriteLine("    >> Adaptador Bluetooth utilizable. Para fijarlo: adaptador = " + c.Id + " en TPWiimote.ini"); }
            else Console.WriteLine("    No es un adaptador Bluetooth.");
        }
        var windows = all.Where(c => c.Service.StartsWith("BTHUSB", StringComparison.OrdinalIgnoreCase)).ToList();
        if (windows.Count != 0)
        {
            Console.WriteLine();
            Console.WriteLine("Adaptadores Bluetooth gestionados por Windows (no sirven tal cual; habría que ponerles el driver WinUSB con Zadig):");
            foreach (var c in windows) Console.WriteLine("  " + c.Id + "   " + c.InstanceId);
        }
        if (!usable)
        {
            Console.WriteLine();
            Console.WriteLine("No hay ningún adaptador Bluetooth con WinUSB enchufado. Enchufa el que usas con el passthrough de Dolphin/Cemu.");
        }
        KnownBonds();
        return usable ? 0 : 3;
    }

    /// <summary>Qué emparejamientos hay guardados y dónde (nunca se muestran las claves).</summary>
    private static void KnownBonds()
    {
        string dir = AppContext.BaseDirectory;
        var config = Config.Load(dir);
        Console.WriteLine();
        Console.WriteLine("Mandos ya emparejados que se pueden aprovechar (se reconocen al pulsar un botón, sin SYNC):");
        int found = 0;
        void Folder(string folder, string label, string pattern)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                foreach (var file in Directory.GetFiles(folder, pattern))
                {
                    if (!Bonds.Peek(file, out var host, out int count)) { Console.WriteLine("  " + label + ": " + file + " (no se puede leer: es de otro usuario de Windows o está dañado)"); continue; }
                    Console.WriteLine("  " + label + ": " + count + " mando(s) del adaptador " + host + "   [" + file + "]");
                    found += count;
                }
            }
            catch { }
        }
        Folder(dir, "propios", "emparejamientos-*.bin");
        foreach (var folder in config.Host.CemuDirs.Distinct(StringComparer.OrdinalIgnoreCase)) Folder(folder, "Cemu", "usb-bluetooth-bonds*.bin");
        foreach (var path in config.Host.DolphinInis.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!File.Exists(path)) continue;
                var ini = Ini.Load(path);
                int vid = ini.GetInt("BluetoothPassthrough", "VID", -1), pid = ini.GetInt("BluetoothPassthrough", "PID", -1);
                int count = Bonds.LoadDolphin(path, (ushort)Math.Max(vid, 0), (ushort)Math.Max(pid, 0)).Count;
                Console.WriteLine("  Dolphin: " + count + " mando(s)" + (vid >= 0 && pid >= 0 ? " del adaptador USB " + vid.ToString("x4") + ":" + pid.ToString("x4") : "") + "   [" + path + "]");
                found += count;
            }
            catch { }
        }
        if (found == 0) Console.WriteLine("  ninguno: habrá que emparejar cada mando una vez con su botón rojo SYNC (tecla S en la prueba).");
        else Console.WriteLine("  Los de Cemu y Dolphin solo valen con el mismo adaptador con el que se emparejaron.");
    }

    private sealed class Live
    {
        private readonly bool _startCalibrating;
        private readonly double _seconds;
        private readonly Config _config;
        private readonly BtHost _host;
        private readonly WiimoteManager _manager;
        private readonly ConcurrentQueue<string> _messages = new();
        private readonly ConcurrentQueue<(int Seat, bool Visible, float X, float Y)> _presses = new();
        private readonly bool[] _lastB = new bool[4];
        private readonly long[] _lastReports = new long[4];
        private readonly double[] _rate = new double[4];
        private readonly List<string> _recent = new();
        private double _lastRateTime;

        // Calibración: 0 = no; 1..4 = esperando esa esquina (sup. izq., sup. der., inf. der., inf. izq.)
        private int _calibration, _calibrationSeat = -1;
        private readonly float[] _cornerX = new float[4], _cornerY = new float[4];
        private static readonly string[] CornerNames = { "SUPERIOR IZQUIERDA", "SUPERIOR DERECHA", "INFERIOR DERECHA", "INFERIOR IZQUIERDA" };
        private string _calibrationNote = "";

        public Live(bool calibrate, double seconds)
        {
            _startCalibrating = calibrate; _seconds = seconds;
            string dir = AppContext.BaseDirectory;
            Log.Open(Path.Combine(dir, "TPWiimote-prueba.log"));
            Log.Sink = text => _messages.Enqueue(text);
            _config = Config.Load(dir);
            Log.Verbose = _config.Verbose;
            _host = new BtHost(_config.Host);
            _manager = new WiimoteManager(_host, _config.Wii);
            _manager.Updated = w =>
            {
                if (w.Seat < 0 || w.Seat >= 4) return;
                bool b = (w.Buttons & (WiiButtons.B | WiiButtons.A)) != 0;
                if (b && !_lastB[w.Seat]) _presses.Enqueue((w.Seat, w.CameraVisible, w.CameraX, w.CameraY));
                _lastB[w.Seat] = b;
            };
        }

        public int Run()
        {
            bool plain = Console.IsOutputRedirected;
            bool keys = !Console.IsInputRedirected;
            Log.Info("Prueba de mandos. Configuración: " + _config.IniPath);
            _host.Start();
            if (_startCalibrating) StartCalibration();
            if (!plain) { try { Console.CursorVisible = false; Console.Clear(); } catch { } }
            double start = Clock.Seconds, nextPlain = 0;
            bool quit = false;
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit = true; };
            int lastWidth = 0, lastHeight = 0;
            while (!quit)
            {
                if (_seconds > 0 && Clock.Seconds - start >= _seconds) break;
                while (keys && Console.KeyAvailable)
                {
                    var key = Console.ReadKey(true);
                    switch (char.ToUpperInvariant(key.KeyChar))
                    {
                        case 'Q': quit = true; break;
                        case 'S': _host.RequestSync(); Log.Info("Búsqueda de mandos nuevos: pulsa el botón rojo SYNC del mando (junto a las pilas)"); break;
                        case 'C': if (_calibration == 0) StartCalibration(); else { _calibration = 0; _calibrationNote = "Calibración cancelada."; } break;
                        case 'V':
                        {
                            // Prueba lo que haya en [Vibracion] del INI, releído ahora: se puede ir ajustando sin cerrar
                            _config.Reload();
                            var rumble = RumbleRules.FromIni(_config.Ini, "", _config.RumbleMs);
                            foreach (var w in _manager.Snapshot())
                            {
                                if (rumble.Mode == RumbleRules.Kind.Burst) { w.StopRumblePattern(); w.RumblePattern(rumble.OnMs, rumble.OffMs, 1500); }
                                else w.Rumble(rumble.Mode == RumbleRules.Kind.Pulse ? rumble.OnMs : 300);
                            }
                            _calibrationNote = "Vibración de [Vibracion]: " + rumble + (rumble.Mode == RumbleRules.Kind.Off ? " (pulso de prueba de 300 ms)" : "");
                            break;
                        }
                        case 'R':
                            foreach (var name in new[] { "ventana", "ventana_jugador1", "ventana_jugador2", "ventana_jugador3", "ventana_jugador4" })
                                if (_config.Ini.Get("Puntero", name) != null) Ini.SetValue(_config.IniPath, "Puntero", name, "");
                            _config.Reload();
                            _calibrationNote = "Calibración borrada: se usa la posición de la barra de TPWiimote.ini.";
                            break;
                    }
                    if (key.Key == ConsoleKey.Escape) quit = true;
                }
                while (_presses.TryDequeue(out var press)) OnPress(press.Seat, press.Visible, press.X, press.Y);
                while (_messages.TryDequeue(out var message))
                {
                    if (plain) Console.WriteLine(message);
                    _recent.Add(message);
                    if (_recent.Count > 8) _recent.RemoveAt(0);
                }
                UpdateRates();
                if (plain)
                {
                    if (Clock.Seconds >= nextPlain)
                    {
                        nextPlain = Clock.Seconds + 2;
                        foreach (var w in _manager.Snapshot()) Console.WriteLine(Describe(w));
                    }
                }
                else
                {
                    try
                    {
                        if (Console.WindowWidth != lastWidth || Console.WindowHeight != lastHeight)
                        {
                            lastWidth = Console.WindowWidth; lastHeight = Console.WindowHeight;
                            Console.Clear();
                        }
                        Draw(lastWidth, lastHeight);
                    }
                    catch { }
                }
                Thread.Sleep(plain ? 50 : 33);
            }
            if (!plain) { try { Console.Clear(); Console.CursorVisible = true; } catch { } }
            Console.WriteLine("Desconectando los mandos...");
            _host.Stop();
            return 0;
        }

        private void UpdateRates()
        {
            double now = Clock.Seconds;
            if (now - _lastRateTime < 1) return;
            double elapsed = now - _lastRateTime;
            _lastRateTime = now;
            Array.Clear(_rate);
            foreach (var w in _manager.Snapshot())
            {
                if (w.Seat < 0 || w.Seat >= 4) continue;
                _rate[w.Seat] = Math.Max(0, (w.Reports - _lastReports[w.Seat]) / elapsed);
                _lastReports[w.Seat] = w.Reports;
            }
        }

        private void StartCalibration()
        {
            _calibration = 1; _calibrationSeat = -1;
            _calibrationNote = "";
        }

        private void OnPress(int seat, bool visible, float x, float y)
        {
            if (_calibration == 0) return;
            if (_calibration > 1 && seat != _calibrationSeat) return;
            if (!visible)
            {
                _calibrationNote = "El mando " + (seat + 1) + " no ve la barra sensora al apuntar ahí. Aléjate un poco de la pantalla y repite.";
                return;
            }
            _calibrationSeat = seat;
            _cornerX[_calibration - 1] = x; _cornerY[_calibration - 1] = y;
            _calibrationNote = "";
            if (_calibration < 4) { _calibration++; return; }
            var window = PointerWindow.Quad(_cornerX, _cornerY);
            if (!window.Valid || Math.Abs(_cornerX[1] - _cornerX[0]) < 120 || Math.Abs(_cornerY[3] - _cornerY[0]) < 70)
            {
                _calibration = 1; _calibrationSeat = -1;
                _calibrationNote = "Las esquinas no forman un rectángulo razonable (¿alguna repetida o en otro orden?); empezamos otra vez.";
                return;
            }
            string value = Config.FormatWindow(window);
            Ini.SetValue(_config.IniPath, "Puntero", "ventana_jugador" + (seat + 1), value);
            bool common = string.IsNullOrWhiteSpace(_config.Ini.Get("Puntero", "ventana"));
            if (common) Ini.SetValue(_config.IniPath, "Puntero", "ventana", value);
            _config.Reload();
            _calibration = 0;
            _calibrationNote = "Calibración guardada para el jugador " + (seat + 1) + (common ? " (y como valor común para los demás)" : "") + ": " + value;
            if (_cornerX[1] < _cornerX[0] || _cornerY[3] < _cornerY[0])
                _calibrationNote += "  OJO: los ejes salen invertidos; comprueba el orden de las esquinas.";
            Log.Info(_calibrationNote);
        }

        private static string Buttons(Wiimote w)
        {
            var names = new (WiiButtons Bit, string Name)[]
            {
                (WiiButtons.A, "A"), (WiiButtons.B, "B"), (WiiButtons.Plus, "+"), (WiiButtons.Minus, "-"), (WiiButtons.Home, "HOME"),
                (WiiButtons.One, "1"), (WiiButtons.Two, "2"), (WiiButtons.Up, "Arriba"), (WiiButtons.Down, "Abajo"),
                (WiiButtons.Left, "Izquierda"), (WiiButtons.Right, "Derecha"),
            };
            var pressed = names.Where(n => (w.Buttons & n.Bit) != 0).Select(n => n.Name).ToList();
            return pressed.Count == 0 ? "(ninguno)" : string.Join(" ", pressed);
        }

        private string Describe(Wiimote w)
        {
            var c = CultureInfo.InvariantCulture;
            string pointer = !w.HasData ? "configurando la cámara..." :
                !w.PointerValid ? "todavía no ha visto la barra sensora" :
                "X " + (w.PointerX * 100).ToString("0.0", c).PadLeft(5) + " %  Y " + (w.PointerY * 100).ToString("0.0", c).PadLeft(5) + " %" +
                (w.Offscreen ? "  FUERA DE PANTALLA" : "") + (w.Shake ? "  AGITADO" : "");
            int rate = w.Seat is >= 0 and < 4 ? (int)Math.Round(_rate[w.Seat]) : 0;
            return "Jugador " + (w.Seat + 1) + "  " + w.Address + "  pila " + (w.Battery < 0 ? "?" : w.Battery + " %") + (w.BatteryLow ? " (BAJA)" : "") +
                   "  " + rate + " informes/s  puntos " + w.VisibleDots + "  puntero: " + pointer + "  botones: " + Buttons(w);
        }

        private void Draw(int width, int height)
        {
            width = Math.Max(40, width - 1);
            var lines = new List<string>();
            lines.Add("TPWiimote - prueba de mandos        [S] emparejar con SYNC   [C] calibrar   [R] borrar calibración   [V] vibrar   [Q] salir");
            lines.Add("");
            lines.Add("Adaptador: " + _host.Status);
            var link = _host.LinkSummary;
            lines.Add(link.Length != 0 ? "Enlaces:   " + link : _host.Online ? "Enlaces:   ninguno. Pulsa cualquier botón en un mando ya emparejado, o S y luego su botón SYNC." : "");
            if (_host.SyncActive) lines.Add("           >>> Buscando mandos nuevos: pulsa el botón rojo SYNC del mando <<<");
            lines.Add("");

            var remotes = _manager.Snapshot();
            foreach (var w in remotes) lines.Add(Describe(w));
            if (remotes.Count != 0) lines.Add("");

            if (_calibration != 0 || _calibrationNote.Length != 0)
            {
                if (_calibration == 1) lines.Add("CALIBRACIÓN (1 de 4): ponte donde vayas a jugar, apunta a la esquina SUPERIOR IZQUIERDA de la pantalla y pulsa B (o A).");
                else if (_calibration != 0) lines.Add("CALIBRACIÓN (" + _calibration + " de 4, jugador " + (_calibrationSeat + 1) + "): ahora la esquina " + CornerNames[_calibration - 1] + " y pulsa B (o A).   [C] cancelar");
                if (_calibrationNote.Length != 0) lines.Add(_calibrationNote);
                lines.Add("");
            }

            // Pantalla en miniatura con la posición de cada puntero
            int logLines = Math.Min(_recent.Count, 6);
            int mapHeight = Math.Clamp(height - lines.Count - logLines - 5, 0, 18);
            if (remotes.Count != 0 && mapHeight >= 6)
            {
                int mapWidth = Math.Min(width - 2, mapHeight * 4);
                var grid = new char[mapHeight][];
                for (int y = 0; y < mapHeight; y++) grid[y] = new string(' ', mapWidth).ToCharArray();
                foreach (var w in remotes)
                {
                    if (!w.PointerValid || w.Offscreen) continue;
                    int px = Math.Clamp((int)(w.PointerX * mapWidth), 0, mapWidth - 1);
                    int py = Math.Clamp((int)(w.PointerY * mapHeight), 0, mapHeight - 1);
                    grid[py][px] = (char)('1' + Math.Clamp(w.Seat, 0, 3));
                }
                lines.Add("+" + new string('-', mapWidth) + "+");
                foreach (var row in grid) lines.Add("|" + new string(row) + "|");
                lines.Add("+" + new string('-', mapWidth) + "+");
                lines.Add("");
            }

            if (logLines != 0)
            {
                lines.Add("Últimos mensajes (todo queda en TPWiimote-prueba.log):");
                foreach (var message in _recent.Skip(_recent.Count - logLines)) lines.Add("  " + message);
            }

            var sb = new StringBuilder();
            int count = Math.Min(lines.Count, Math.Max(1, height - 1));
            for (int i = 0; i < Math.Max(1, height - 1); i++)
            {
                string line = i < count ? lines[i] : "";
                if (line.Length > width) line = line[..width];
                sb.Append(line.PadRight(width));
                if (i < Math.Max(1, height - 1) - 1) sb.Append('\n');
            }
            Console.SetCursorPosition(0, 0);
            Console.Write(sb.ToString());
        }
    }
}
