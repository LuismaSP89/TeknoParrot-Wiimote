using System.Globalization;
using TPWiimote.Bt;
using TPWiimote.Wii;

namespace TPWiimote;

/// <summary>Lo que se puede asignar a un botón del juego: los botones del mando y tres gestos.</summary>
public enum VButton
{
    A, B, Plus, Minus, Home, One, Two, Up, Down, Left, Right,
    Shake,          // agitar el mando
    Offscreen,      // apuntar fuera de la pantalla (mientras dure)
    OffscreenShot,  // apretar B apuntando fuera de la pantalla
    Count,
}

/// <summary>Reglas "botón del mando -> botón(es) del juego" para un perfil de TeknoParrot.</summary>
public sealed class ButtonRules
{
    public static readonly string[] Keys =
    {
        "A", "B", "Mas", "Menos", "Home", "Uno", "Dos", "Arriba", "Abajo", "Izquierda", "Derecha",
        "Agitar", "FueraDePantalla", "DisparoFuera",
    };

    private static readonly string[] Aliases =
    {
        "A", "B", "Plus", "Minus", "Home", "One", "Two", "Up", "Down", "Left", "Right",
        "Shake", "Offscreen", "OffscreenShot",
    };

    private readonly string[] _specs = new string[(int)VButton.Count];

    /// <summary>[Botones] da las reglas generales y [Botones.Perfil] las cambia para un juego.</summary>
    public static ButtonRules FromIni(Ini ini, string profileName)
    {
        var rules = new ButtonRules();
        for (int i = 0; i < (int)VButton.Count; i++)
        {
            rules._specs[i] =
                ini.Get("Botones." + profileName, Keys[i]) ?? ini.Get("Botones." + profileName, Aliases[i]) ??
                ini.Get("Botones", Keys[i]) ?? ini.Get("Botones", Aliases[i]) ?? "";
        }
        return rules;
    }

    public string Spec(VButton button) => _specs[(int)button];

    /// <summary>
    /// Nombres de botones del juego que debe pulsar este botón del mando para el jugador dado.
    /// En la regla, "|" separa alternativas (vale la primera que exista en el juego), "+" une varios
    /// botones que se pulsan a la vez y {n} es el número de jugador.
    /// </summary>
    public List<string> Resolve(VButton button, int player, IReadOnlyCollection<string> gameButtons)
    {
        var result = new List<string>();
        foreach (var alternative in _specs[(int)button].Split('|'))
        {
            foreach (var part in alternative.Split('+'))
            {
                var wanted = part.Trim().Replace("{n}", player.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
                if (wanted.Length == 0) continue;
                var real = gameButtons.FirstOrDefault(g => string.Equals(g.Trim(), wanted, StringComparison.OrdinalIgnoreCase));
                if (real != null && !result.Contains(real)) result.Add(real);
            }
            if (result.Count != 0) break;
        }
        return result;
    }
}

/// <summary>Vibración del mando al disparar: nada, un pulso por disparo o ráfagas mientras se mantiene el gatillo.</summary>
public sealed class RumbleRules
{
    public enum Kind { Off, Pulse, Burst }
    public Kind Mode;
    public int OnMs = 50, OffMs = 70;
    public bool OffscreenShots;
    /// <summary>Botones del mando que hacen vibrar: por defecto solo el gatillo (B).</summary>
    public WiiButtons Buttons = WiiButtons.B;
    /// <summary>
    /// De dónde sale la vibración: del juego si hay ficha [Memoria] para él (Auto), solo de los botones,
    /// o de las dos cosas a la vez.
    /// </summary>
    public enum Origin { Auto, Button, Both }
    public Origin Source;
    /// <summary>Duración del pulso largo de un "golpe" avisado por el juego.</summary>
    public int HitMs = 150;

    /// <summary>
    /// [Vibracion.Perfil] manda sobre [Vibracion]. Sin "modo" en ninguno de los dos vale el ajuste
    /// antiguo, vibracion_disparo_ms de [General] (un pulso de esa duración, 0 = nada).
    /// </summary>
    public static RumbleRules FromIni(Ini ini, string profileName, int legacyMs)
    {
        string? Value(string key) => ini.Get("Vibracion." + profileName, key) ?? ini.Get("Vibracion", key);
        var rules = new RumbleRules();
        string mode = (Value("modo") ?? "").Trim().ToLowerInvariant();
        if (mode.Length == 0)
        {
            rules.Mode = legacyMs > 0 ? Kind.Pulse : Kind.Off;
            rules.OnMs = Math.Max(legacyMs, 10);
        }
        else rules.Mode = mode.StartsWith("r") || mode.StartsWith("b") ? Kind.Burst
                        : mode.StartsWith("p") ? Kind.Pulse : Kind.Off; // rafaga/ráfaga/burst, pulso/pulse, no/off/0
        if (int.TryParse(Value("pulso_ms"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int on)) rules.OnMs = on;
        if (int.TryParse(Value("pausa_ms"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int off)) rules.OffMs = off;
        rules.OnMs = Math.Clamp(rules.OnMs, 10, 1000);
        rules.OffMs = Math.Clamp(rules.OffMs, 0, 2000);
        string outside = (Value("disparo_fuera") ?? "").Trim().ToLowerInvariant();
        rules.OffscreenShots = outside is "1" or "si" or "sí" or "true" or "yes";
        string origin = (Value("origen") ?? "").Trim().ToLowerInvariant();
        rules.Source = origin.StartsWith("amb") || origin == "both" ? Origin.Both
                     : origin.StartsWith("bot") || origin.StartsWith("but") ? Origin.Button : Origin.Auto; // ambos, boton/botón, juego/auto/vacío
        if (int.TryParse(Value("golpe_ms"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int hit)) rules.HitMs = hit;
        rules.HitMs = Math.Clamp(rules.HitMs, 10, 1000);
        if (Value("botones") is { } buttons)
        {
            rules.Buttons = WiiButtons.None;
            foreach (var part in buttons.Split(new[] { ',', '+', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
                rules.Buttons |= part.Trim().ToLowerInvariant() switch
                {
                    "a" => WiiButtons.A, "b" => WiiButtons.B,
                    "uno" or "one" or "1" => WiiButtons.One, "dos" or "two" or "2" => WiiButtons.Two,
                    "mas" or "más" or "plus" => WiiButtons.Plus, "menos" or "minus" => WiiButtons.Minus,
                    "arriba" or "up" => WiiButtons.Up, "abajo" or "down" => WiiButtons.Down,
                    "izquierda" or "left" => WiiButtons.Left, "derecha" or "right" => WiiButtons.Right,
                    _ => WiiButtons.None,
                };
            if (rules.Buttons == WiiButtons.None) rules.Mode = Kind.Off;
        }
        return rules;
    }

    private string Who()
    {
        if (Buttons == WiiButtons.B) return "el gatillo";
        var names = new List<string>();
        foreach (var (button, name) in new[] { (WiiButtons.A, "A"), (WiiButtons.B, "B"), (WiiButtons.One, "1"), (WiiButtons.Two, "2"),
                     (WiiButtons.Plus, "+"), (WiiButtons.Minus, "-"), (WiiButtons.Up, "arriba"), (WiiButtons.Down, "abajo"),
                     (WiiButtons.Left, "izquierda"), (WiiButtons.Right, "derecha") })
            if ((Buttons & button) != 0) names.Add(name);
        return string.Join(" o ", names);
    }

    public override string ToString() => Mode switch
    {
        Kind.Pulse => "un pulso de " + OnMs + " ms " + (Buttons == WiiButtons.B ? "por disparo" : "al pulsar " + Who()),
        Kind.Burst => OffMs == 0 ? "continua mientras se mantiene " + Who()
                                 : "ráfagas de " + OnMs + " ms cada " + (OnMs + OffMs) + " ms mientras se mantiene " + Who(),
        _ => "desactivada",
    };
}

public sealed class Config
{
    public const string FileName = "TPWiimote.ini";
    public string Dir = ".";
    public string IniPath = "";
    public Ini Ini = new();
    public HostOptions Host = new();
    public WiimoteSettings Wii = new();
    public int RumbleMs;
    public bool Verbose;

    public static Config Load(string dir)
    {
        var config = new Config { Dir = dir, IniPath = Path.Combine(dir, FileName) };
        try
        {
            if (!File.Exists(config.IniPath)) File.WriteAllText(config.IniPath, DefaultText.Replace("\r\n", "\n").Replace("\n", "\r\n"), new System.Text.UTF8Encoding(false));
        }
        catch { }
        config.Reload();
        return config;
    }

    /// <summary>Vuelve a leer el fichero (botones, puntero y calibración se pueden cambiar sin cerrar TeknoParrot).</summary>
    public void Reload()
    {
        var ini = File.Exists(IniPath) ? Ini.Load(IniPath) : Ini.Parse(DefaultText);
        Ini = ini;
        Verbose = ini.GetBool("General", "registro_detallado", false);
        RumbleMs = Math.Clamp(ini.GetInt("General", "vibracion_disparo_ms", 0), 0, 1000);

        Host.Adapter = ini.Get("General", "adaptador", "auto");
        Host.DataDir = Dir;
        Host.CemuDirs = new List<string>();
        foreach (var entry in SplitPaths(ini.Get("General", "cemu", "")))
        {
            var profiles = Path.Combine(entry, "controllerProfiles");
            Host.CemuDirs.Add(Directory.Exists(profiles) ? profiles : entry);
        }
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (appData.Length != 0) Host.CemuDirs.Add(Path.Combine(appData, "Cemu", "controllerProfiles"));
        Host.DolphinInis = SplitPaths(ini.Get("General", "dolphin", "")).ToList();
        if (documents.Length != 0) Host.DolphinInis.Add(Path.Combine(documents, "Dolphin Emulator", "Config", "Dolphin.ini"));
        if (appData.Length != 0) Host.DolphinInis.Add(Path.Combine(appData, "Dolphin Emulator", "Config", "Dolphin.ini"));

        Wii.BarAbove = !ini.Get("Puntero", "barra", "arriba").Trim().StartsWith("ab", StringComparison.OrdinalIgnoreCase);
        Wii.IrSensitivity = Math.Clamp(ini.GetInt("Puntero", "sensibilidad_ir", 3), 1, 5);
        Wii.Smoothing = (float)Math.Clamp(ini.GetDouble("Puntero", "suavizado", 1), 0, 5);
        Wii.ShakeThresholdG = (float)Math.Clamp(ini.GetDouble("Puntero", "agitar_g", 2.2), 1.3, 4);
        Wii.Window = ParseWindow(ini.Get("Puntero", "ventana"));
        for (int i = 0; i < 4; i++) Wii.Windows[i] = ParseWindow(ini.Get("Puntero", "ventana_jugador" + (i + 1)));
    }

    private static IEnumerable<string> SplitPaths(string value)
    {
        foreach (var part in value.Split('|'))
        {
            var path = part.Trim().Trim('"');
            if (path.Length != 0) yield return path;
        }
    }

    public static PointerWindow? ParseWindow(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split(',');
        if (parts.Length != 4 && parts.Length != 8) return null;
        var v = new float[parts.Length];
        for (int i = 0; i < v.Length; i++)
            if (!float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v[i])) return null;
        var window = v.Length == 4
            ? PointerWindow.Rect(v[0], v[1], v[2], v[3])
            : PointerWindow.Quad(new[] { v[0], v[2], v[4], v[6] }, new[] { v[1], v[3], v[5], v[7] });
        return window.Valid ? window : null;
    }

    public static string FormatWindow(PointerWindow w)
    {
        var values = w.IsRect
            ? new[] { w.Left, w.Top, w.Right, w.Bottom }
            : new[] { w.X[0], w.Y[0], w.X[1], w.Y[1], w.X[2], w.Y[2], w.X[3], w.Y[3] };
        return string.Join(", ", values.Select(f => f.ToString("0.#", CultureInfo.InvariantCulture)));
    }

    public const string DefaultText = @"; TPWiimote: mandos de Wii como pistolas en TeknoParrot.
; Los cambios de [Puntero] y [Botones] se aplican al arrancar el siguiente juego; los de [General],
; al abrir TeknoParrot. Las líneas que empiezan por ; son comentarios.

[General]
; Adaptador Bluetooth con driver WinUSB (el del passthrough de Dolphin/Cemu): auto, o VID:PID
; en hexadecimal, por ejemplo 057e:0305
adaptador = auto
; Carpetas de Cemu y ficheros Dolphin.ini de los que tomar los mandos ya emparejados (solo se leen).
; Varias rutas separadas por |. Las ubicaciones habituales se miran siempre.
cemu =
dolphin =
; 1 = más detalle en TPWiimote.log
registro_detallado = 0

[Puntero]
; Dónde está la barra sensora respecto a la pantalla: arriba o abajo (solo cuenta si no has calibrado)
barra = arriba
; Sensibilidad de la cámara del mando, de 1 a 5 (como en el menú de la Wii)
sensibilidad_ir = 3
; Suavizado del puntero: 0 = ninguno, 1 = normal, 2 = más suave
suavizado = 1
; Fuerza (en g) a partir de la cual un movimiento brusco cuenta como ""Agitar""
agitar_g = 2.2
; La calibración la escribe ""TPWiimote.exe calibrar"": zona de la cámara del mando que equivale a la
; pantalla. Ocho números = las cuatro esquinas (x, y de: arriba izquierda, arriba derecha, abajo derecha,
; abajo izquierda); cuatro números = un rectángulo (izquierda, arriba, derecha, abajo).
; ""ventana"" vale para todos los mandos; ""ventana_jugador1"".. solo para ese jugador.
; ventana = 181.5, 283.5, 841.5, 653.5

; ---------------------------------------------------------------------------------------------
; VIBRACIÓN del mando. En los juegos de los que se sabe dónde anotan en su memoria cuándo tiene que
; vibrar el arma (ahora: Luigi's Mansion, House of the Dead Scarlet Dawn, Deadstorm Pirates, Sailor
; Zombie y Dark Escape 4D), TPWiimote lo lee de ahí y el mando vibra cuando lo pide el juego. En los
; demás, o si esa señal no aparece, la vibración sigue al gatillo (botón B).
;   modo = no       sin vibración
;   modo = pulso    un pulso de pulso_ms por cada disparo
;   modo = rafaga   pulsos de pulso_ms separados por pausa_ms mientras mantienes el gatillo
;                   (un toque corto da un solo pulso; pausa_ms = 0 es vibración continua)
; El motor del mando solo sabe encenderse y apagarse: pulsos más cortos y pausas más largas dan una
; vibración más floja; por debajo de unos 25 ms de pulso casi no se nota.
; disparo_fuera = 1 hace vibrar también los disparos fuera de pantalla que valen como recarga.
; botones = B es lo normal (solo vibra el gatillo); ""botones = A, B"" hace vibrar también con A.
; origen = juego   lo normal: manda el juego donde se pueda y, donde no, los botones
; origen = boton   siempre por botón, aunque el juego dé señal
; origen = ambos   las dos cosas a la vez
; golpe_ms = 150   duración del pulso largo que dan algunos juegos (un fantasma capturado, un golpe recibido)
; Con la señal del juego, ""modo"", ""pulso_ms"" y ""pausa_ms"" siguen valiendo: marcan cómo vibra el motor.
; Por juego: [Vibracion.NombreDelPerfil]. La tecla V de TPWiimote.exe prueba lo que pongas en [Vibracion].
; ---------------------------------------------------------------------------------------------
[Vibracion]
modo = rafaga
pulso_ms = 50
pausa_ms = 70
disparo_fuera = 0
origen = juego
golpe_ms = 150

; La aspiradora: un zumbido flojo y seguido en vez de un tableteo
[Vibracion.LuigisMansion]
pulso_ms = 30
pausa_ms = 40
; Si la señal del juego no aparece, vibran A (la aspiradora) y B (el destello de la linterna)
botones = A, B

; Juegos de los que solo se sabe leer el golpe recibido (y poco más): el gatillo vibra por botón y,
; además, lo que avise el juego
[Vibracion.Castlevania]
origen = ambos

[Vibracion.LethalEnforcers3]
origen = ambos

; ---------------------------------------------------------------------------------------------
; MEMORIA. Dónde anota cada juego la vibración. Las fichas de los juegos conocidos van dentro de
; TPWiimote y no hay que escribir nada aquí. Una sección [Memoria.NombreDelPerfil] sirve para añadir
; un juego o corregir una ficha sin recompilar (la de aquí manda sobre la incluida):
;   proceso  = ejecutable del juego, sin .exe (si puede ser uno de varios, separados por comas)
;   motor1   = dirección        vibra mientras ese byte no sea 0 (el 1 es el jugador; hasta 4)
;   disparo1 = dirección        un pulso corto cada vez que el byte pasa de 0 a otro valor
;   golpe1   = dirección        lo mismo, con un pulso largo (golpe_ms)
;   jugando1 = dirección        las señales de ese jugador solo cuentan si ese byte no es 0
;   jugando  = dirección        lo mismo para todos los jugadores a la vez
;              (detrás puede ir ""& máscara"" y ""= valor"": cuenta solo si vale eso, o ""!= valor"":
;              solo si no lo vale; varias condiciones separadas por comas tienen que cumplirse todas)
;   md5      = MD5 del ejecutable para el que vale la ficha (opcional; varios, separados por comas)
; Si el juego tiene varias versiones que lo anotan en sitios distintos, cada una de las otras va en una
; sección [Memoria.NombreDelPerfil.Versión] con su propio ""jugando"" y sus señales.
; motorN, disparoN y golpeN admiten varias señales separadas por comas. Un golpe sin ""cambia"", ""baja""
; ni ""sube"" vibra seguido mientras su señal siga activa (un segundo como mucho).
; Delante de la dirección puede ir ""cambia"" (avisa cuando el valor cambia a otro que no sea 0: bits
; que alternan), ""baja"" (avisa cuando disminuye: la vida) o ""sube"" (cuando aumenta: un contador de
; disparos); detrás, ""& máscara"". Los números van en hexadecimal, ""base"" es donde está cargado el
; ejecutable, ""base.Nombre"" es la variable que el ejecutable exporta con ese nombre (los emuladores
; publican así su memoria: base.EEmem en PCSX2x6) y [x] es el puntero guardado en x. En cada
; dirección se lee un byte; con "":2"" o "":4"" detrás, un número de 2 o de 4 bytes.
; Ejemplos:   disparo1 = sube [base+3087750]+3A0        golpe1 = baja [base+2945C8]+6C:4
; ---------------------------------------------------------------------------------------------

; ---------------------------------------------------------------------------------------------
; PANTALLA. Hay juegos que solo saben dibujar a un tamaño fijo (Luigi's Mansion: 1920x1080) y no
; tienen opción de resolución: en una pantalla 4K salen en una esquina, ocupando un cuarto, y pueden
; no atender a los controles. TeknoParrot los arranca siempre en modo ""alta resolución""; con
;   escalado = windows
; TPWiimote hace que sea Windows quien estire su imagen hasta llenar la pantalla, como si la pantalla
; fuese de 1920x1080 (hace falta tener la escala de Windows al 200 % en 4K, que es lo habitual).
; Solo por juego: [Pantalla.NombreDelPerfil]. ""escalado = juego"" o quitar la sección lo deja como
; lo hace TeknoParrot. En TPWiimote.log se ve, al arrancar el juego, cómo ha quedado su ventana.
; ---------------------------------------------------------------------------------------------
[Pantalla.LuigisMansion]
escalado = windows

; ---------------------------------------------------------------------------------------------
; BOTONES. A la izquierda, el botón del mando; a la derecha, el nombre del botón tal como aparece
; en la pantalla de controles de TeknoParrot. {n} es el número de jugador (el primer mando que se
; conecta es el jugador 1). ""|"" separa alternativas (vale la primera que exista en el juego) y ""+""
; pulsa varios a la vez. Botones del mando: A, B, Mas, Menos, Home, Uno, Dos, Arriba, Abajo,
; Izquierda, Derecha. Gestos: Agitar, FueraDePantalla (mientras apuntas fuera de la pantalla) y
; DisparoFuera (apretar B apuntando fuera; si tiene algo asignado, ese disparo no cuenta como B).
; El puntero se asigna solo a ""Player {n} Light Gun"". En TPWiimote.log se ve, al arrancar cada
; juego, qué ha quedado asignado y qué botones del juego están libres.
; ---------------------------------------------------------------------------------------------
[Botones]
B = Player {n} Gun Trigger | Player {n} Trigger | P{n} Trigger Left | P{n} Trigger | Player {n} Shoot
A = Player {n} Reload | Player {n} Sub Trigger | P{n} Trigger Right | Player {n} Grenade | Player {n} Action
Mas = Player {n} Start | P{n} Start
Menos = Coin {n} | Coin | Coin 1 | Coin Chute
DisparoFuera = Player {n} Reload
Home =
Uno =
Dos =
Arriba =
Abajo =
Izquierda =
Derecha =
Agitar = Player {n} Reload | P{n} Reload | Reload P{n}
FueraDePantalla =

; Ajustes por juego: [Botones.NombreDelPerfil] (el nombre del .xml de UserProfiles, sin extensión)

[Botones.HOTD4ELF2]
A = Player {n} Grenade
Abajo = Player {n} Reload
Agitar = Player {n} Reload

[Botones.HOTD4]
A = Player {n} Grenade
Abajo = Player {n} Reload
Agitar = Player {n} Reload

[Botones.HOTD4SPELF2]
A = Player {n} Grenade
Abajo = Player {n} Reload
Agitar = Player {n} Reload

[Botones.HOTDSD]
B = Player {n} Gun Trigger
A = Player {n} Sub Trigger

[Botones.LuigisMansion]
B = Player {n} Vacuum Button
A = Player {n} Vacuum Lever
FueraDePantalla = Player {n} Vacuum Screen Out
DisparoFuera =
Dos = Select Switch

[Botones.SilentHill]
B = Player {n} Trigger
A = Player {n} Reload
Izquierda = Player {n} Option L
Derecha = Player {n} Option R

[Botones.AKB48]
B = P{n} Trigger Left
A = P{n} Trigger Right
Arriba = Up Select
Abajo = Down Select
Home = Enter

[Botones.DarkEscape4D]
B = P{n} Trigger Left
A = P{n} Trigger Right
Arriba = Up Select
Abajo = Down Select
Home = Enter
Dos = 2D/3D Toggle

[Botones.DSPS]
B = P{n} Trigger Left
A = P{n} Trigger Right
Izquierda = Wheel Left
Derecha = Wheel Right
Arriba = Up Select
Abajo = Down Select
Home = Enter

[Botones.timecrs4]
B = Gun Trigger
A = Foot Pedal
Arriba = Select Up
Abajo = Select Down
Home = Enter

[Botones.RazingStorm]
B = Player {n} Trigger
A = Player {n} Footpedal
Arriba = Up Select
Abajo = Down Select
Home = Enter

[Botones.timecrs3]
B = Gun Trigger
A = Foot Pedal
Arriba = Select Up
Abajo = Select Down
Home = Enter

; Los dos pedales, en la cruceta; A cambia de arma
[Botones.TC5]
B = Gun Trigger
A = Gun Button
Izquierda = Left Pedal
Derecha = Right Pedal
Arriba = Up Select Sw
Abajo = Down Select Sw
Home = Enter Sw

; Los dos pedales (esconderse a un lado o al otro), en la cruceta
[Botones.2SpicyElf2]
B = Player 1 Gun Trigger
A = Reload
Izquierda = Pedal Left
Derecha = Pedal Right
Mas = Player 1 Start
Menos = Coin 1
DisparoFuera = Reload
Agitar = Reload

; B es el látigo (botón rojo) y A el arma secundaria (botón amarillo)
[Botones.Castlevania]
B = Player {n} Whip Red
A = Player {n} Whip Yellow

[Botones.HauntedMuseumII]
A = P{n} Action

[Botones.LethalEnforcers3]
A = Player {n} Option
Abajo = Player {n} Reload

[Botones.JurassicPark]
B = Trigger P{n}
A = Grenades P{n}
Mas = Start Button P{n}
Arriba = TestMenu Up
Abajo = TestMenu Down
Home = TestMenu OK
Uno = TestMenu Back

[Botones.Terminator]
B = Trigger P{n}
A = Grenades P{n}
Mas = Start Button P{n}
Abajo = Reload P{n}
DisparoFuera = Reload P{n}
Agitar = Reload P{n}

[Botones.PointBlankX]
Arriba = Test Menu Up
Abajo = Test Menu Down
Home = Enter Switch
";
}
