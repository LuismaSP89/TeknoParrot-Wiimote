# TPWiimote: instrucciones para continuar el desarrollo

Este documento está escrito para quien tenga que retomar el proyecto sin saber nada de él, sea una
persona o una IA. Explica qué hace cada parte, de qué depende, cómo se compila, se prueba y se
instala, y qué hay que mirar cuando algo deja de funcionar.

- Autor: LuismaSP89. Repositorio: https://github.com/LuismaSP89/TeknoParrot-Wiimote
- Licencia: MPL-2.0 (la parte Bluetooth deriva de Cemu, que es MPL-2.0).
- Todo el texto que ve el usuario (registro, ini, ayuda) y los comentarios del código están en
  castellano. Mantenerlo así.

## 1. Qué es

Un añadido para TeknoParrot (emulador de recreativas, Windows) que usa mandos de Wii reales como
pistolas de luz: el puntero infrarrojo mueve la mira y los botones disparan, recargan, etc.

No usa el Bluetooth de Windows. Habla directamente con un adaptador Bluetooth USB que tenga puesto
el driver WinUSB (el mismo montaje que el "Bluetooth passthrough" de Dolphin y de Cemu), con una
pila Bluetooth propia en modo usuario. Hasta 4 mandos; el primero que se conecta es el jugador 1.

No modifica ningún fichero de TeknoParrot. Todo vive en una subcarpeta `Wiimote` dentro de la
carpeta de TeknoParrot; para desinstalarlo se borra esa carpeta.

## 2. Cómo funciona, de principio a fin

```
TeknoParrotWiimote.exe            (src/Launcher, .NET Framework, 6 KB)
  pone DOTNET_STARTUP_HOOKS=...\TPWiimote.Hook.dll y lanza ..\TeknoParrotUi.exe con los mismos argumentos
        |
TeknoParrotUi.exe                 (de TeknoParrot; .NET 8 con runtime propio)
  .NET llama a StartupHook.Initialize() antes de su Main   (src/Hook/StartupHook.cs)
        |
TpBridge.Start()                  (src/Hook/TpBridge.cs) en un hilo de fondo
  - abre TPWiimote.log, lee TPWiimote.ini
  - arranca BtHost (Bluetooth) y WiimoteManager (mandos)
  - arranca ScalingGuard (escalado de pantalla, sección 6)
  - 10 veces por segundo mira si TeknoParrot tiene un juego en marcha
  - si el juego tiene ficha [Memoria], localiza su proceso para leer la señal de vibración (5.1)
        |
con un juego en marcha, por cada informe de un mando (unos 200 por segundo):
  TpBridge.OnWiimote() -> llama por reflexión a métodos del oyente de RawInput de TeknoParrot
```

### 2.1 El lanzador y el startup hook

`DOTNET_STARTUP_HOOKS` es un mecanismo oficial de .NET: una DLL con una clase `StartupHook` sin
espacio de nombres y un método `public static void Initialize()` que el runtime ejecuta antes del
`Main` de la aplicación. `StartupHook.Initialize`:

- quita la variable de entorno dentro del proceso, para que no la hereden los juegos;
- solo sigue si el proceso se llama `TeknoParrotUi` (o si `TPWIIMOTE_FORZAR=1`, para pruebas);
- nunca deja escapar una excepción: pase lo que pase, TeknoParrot tiene que arrancar igual.

El lanzador se compila con el `csc.exe` de .NET Framework (C# 5) para no depender de nada. Variable
`TPWIIMOTE_DESTINO` = ruta de otro `TeknoParrotUi.exe` (solo para pruebas).

### 2.2 El puente con TeknoParrot (lo más frágil)

TeknoParrot es de código cerrado. El puente depende de **nombres internos** de
`TeknoParrotUi.Common.dll` (está en `libs\` de TeknoParrot), que pueden cambiar con una
actualización. Hecho y probado con TeknoParrot 2.0.0.205 (diciembre de 2026). Todo se busca por
reflexión en `TpBridge.Resolve()`; si falta algo imprescindible el añadido se desactiva solo y lo
dice en el registro ("ESTA VERSIÓN DE TEKNOPARROT NO ES COMPATIBLE: falta ..."), sin afectar a
TeknoParrot.

Clase `TeknoParrotUi.Common.InputListening.InputListenerRawInput` (el oyente que TeknoParrot usa
cuando el juego tiene "Input API" = RawInput, que es el caso de los juegos de pistola):

| Miembro | Para qué |
|---|---|
| `_encoderHandler` (estático, delegado) | su `.Target` es el oyente vivo: así se sabe que hay un juego en marcha |
| `KillMe` (estático, bool) | true cuando la sesión está terminando |
| `_gameProfile` (estático) | perfil del juego: `ProfileName`, `JoystickButtons` (filas con `ButtonName`, `InputMapping`, `HideWithRawInput`) |
| `WriteGunPosition(fila, float x, float y)` | posición de la pistola, x e y de 0 a 1; la fila es la de `InputMapping` = `P1LightGun`..`P4LightGun` |
| `HandleButtonForTests(fila, bool pulsado, string dispositivo)` | pulsa o suelta un botón del juego |
| `HasInputFocus` (propiedad, opcional) | TeknoParrot solo acepta entrada con la ventana del juego en primer plano |
| `_windowHandle` (opcional) | ventana del juego, solo para describirla en el registro |

`HandleButtonForTests` y `WriteGunPosition` son los mismos caminos que usa TeknoParrot con el ratón;
el resto (JVS, memoria compartida con el juego) lo hace TeknoParrot como siempre.

Reglas del puente que conviene no romper:

- Sin foco en la ventana del juego no se envía nada ni vibra el mando (igual que con el ratón).
- Varios botones del mando pueden ir al mismo botón del juego: se suelta cuando se sueltan todos
  (`Seat.Held`).
- Al terminar la sesión o desconectarse un mando se sueltan sus botones (`ReleaseSeat`).
- Si una llamada a TeknoParrot lanza una excepción, se abandona esa sesión y se anota.

### 2.3 Si TeknoParrot se actualiza y deja de funcionar

1. Mirar `TPWiimote.log`: dice qué miembro falta.
2. Descompilar `libs\TeknoParrotUi.Common.dll` de la versión nueva (por ejemplo con `ilspycmd -p -o
   carpeta TeknoParrotUi.Common.dll`; ILSpy es libre) y buscar en
   `TeknoParrotUi.Common.InputListening\InputListenerRawInput.cs` cómo se llaman ahora esas piezas.
3. Ajustar `TpBridge.Resolve()` y, si cambia el flujo, `Poll()`/`OnWiimote()`.
4. Pasar las pruebas contra la DLL real (sección 8): cargan esa DLL y recorren los perfiles.

El código descompilado de TeknoParrot es solo para consulta: **no se copia al repositorio**.

## 3. Bluetooth (src/Core/Bt)

Pila Bluetooth mínima en modo usuario, port a C# de la del fork LuismaSP89/Cemu (que deriva de
CemuX). Esos ficheros llevan la cabecera MPL-2.0 y hay que conservarla.

- `WinUsbDevice.cs`: enumera dispositivos con driver WinUSB (SetupAPI) y habla con ellos con
  `winusb.dll`, sin libusb. `LooksBluetooth` descarta los que no son Bluetooth (clase E0 en sus
  identificadores compatibles); en modo `adaptador = auto` solo se abren los que lo parecen.
- `HciSession.cs`: HCI + L2CAP + lo justo de HID para mandos de Wii: búsqueda (botón SYNC),
  emparejamiento con clave de enlace, reconexión de mandos ya emparejados (el mando llama al
  adaptador), modo sniff de 5 ms (200 informes por segundo, como la consola), LEDs.
  Dos detalles que costaron: los paquetes ACL pueden llegar antes que el evento "conexión completa"
  (se guardan en `_early`), y la petición del canal 0x13 puede llegar antes de terminar la
  autenticación (se retiene en `HeldId`/`HeldPeer` y se contesta después).
- `BtHost.cs`: hilo que abre el adaptador, lo reabre si falla el transporte y reparte asientos
  (jugador 1..4 por orden de conexión).
- `Bonds.cs`: emparejamientos. Los propios van en `emparejamientos-<adaptador>.bin`, cifrados con
  DPAPI para el usuario de Windows (no sirven en otro equipo ni tras formatear: se vuelve a pulsar
  SYNC). Además **lee, sin escribir nunca**, los de Cemu (`controllerProfiles\usb-bluetooth-bonds*.bin`)
  y los de `Dolphin.ini`, para que los mandos ya emparejados allí funcionen sin hacer nada.
  Nunca se escriben claves de enlace en el registro ni en pantalla.

El adaptador solo lo puede tener abierto un programa: con Dolphin o Cemu usándolo, aquí da
"Acceso denegado" (y al revés).

## 4. Mandos y puntero (src/Core/Wii)

- `Wiimote.cs`: informes HID del mando (botones, acelerómetro, cámara infrarroja en modo extendido),
  inicialización de la cámara, vibración. El motor solo sabe encenderse y apagarse: `Rumble(ms)` es
  un pulso y `RumblePattern(on, off, durante)` una ráfaga que **caduca sola** si no se renueva (así
  un mando nunca se queda vibrando si el juego o TeknoParrot se cierran).
  Agitar = módulo del acelerómetro por encima de `agitar_g` (2,2 g) durante 200 ms.
- `Pointer.cs`: de los dos puntos de la barra sensora a una posición 0..1 en pantalla.
  - Sin calibrar: el rectángulo que usa la Wii para 16:9.
  - Calibrado con 4 esquinas (`PointerWindow.Quad`): modelo geométrico exacto. Primero la dirección
    de puntería respecto a la barra, corrigiendo la perspectiva de la cámara (focal 1380 px):
    `xn=(511.5-camX)/F; yn=(camY-383.5)/F; k=sqrt(1+yn²); tx=-xn/k; ty=-yn*sqrt(1+xn²+yn²)/k`;
    después una homografía (cuadrado unidad -> cuadrilátero de las 4 esquinas, invertida).
    Error del modelo < 0,3 %; con los píxeles enteros de la cámara, alrededor del 1 %.
  - El giro del mando se corrige con el acelerómetro y se suaviza en cambios pequeños.

## 5. Configuración (src/Core/Config.cs)

`TPWiimote.ini` se crea solo con `Config.DefaultText` (ahí está documentada cada opción; es la
referencia). Se relee al empezar cada juego, sin cerrar TeknoParrot. Secciones:

- `[General]`: adaptador, carpetas de Cemu/Dolphin de donde leer emparejamientos, registro detallado.
- `[Puntero]`: barra arriba/abajo, sensibilidad, suavizado, umbral de agitar, calibración (`ventana`).
- `[Botones]` y `[Botones.Perfil]`: botón del mando -> nombre del botón del juego tal como sale en
  TeknoParrot. `|` separa alternativas (vale la primera que exista), `+` pulsa varios, `{n}` es el
  número de jugador. Gestos: `Agitar`, `FueraDePantalla`, `DisparoFuera`.
- `[Vibracion]` y `[Vibracion.Perfil]`: `modo = rafaga|pulso|no`, `pulso_ms`, `pausa_ms`,
  `disparo_fuera`, `botones` (qué botones del mando vibran; por defecto solo B), `origen =
  juego|boton|ambos`, `golpe_ms`.
- `[Memoria.Perfil]`: ficha de la señal de vibración de un juego (5.1). Las de los juegos conocidos
  van dentro del código; en el ini solo para añadir o corregir.
- `[Pantalla.Perfil]`: `escalado = windows` (sección 6). Solo por juego.

"Perfil" es el `ProfileName` de TeknoParrot (el nombre del XML en `UserProfiles`).

### 5.1 Vibración marcada por el juego (src/Core/GameSignals.cs)

TeknoParrot no expone el retroceso de las pistolas (su emulación JVS descarta las salidas de los
juegos), pero el juego sigue anotando en su propia memoria cuándo tiene que vibrar el arma.
`GameSignals` lo lee del proceso del juego con `ReadProcessMemory` (**solo lectura: nunca se
escribe ni se inyecta nada en el juego**) y lo reduce a tres cosas por jugador:

- `motor`: vibra mientras la señal esté activa, con el patrón de `[Vibracion]` (modo, pulso, pausa);
- `disparo`: un pulso de `pulso_ms` por aviso;
- `golpe`: un pulso de `golpe_ms` (150) por aviso; si la señal es de nivel, vibra seguido mientras
  siga activa (como mucho `GameSignals.HitHoldMs`, un segundo). Sirve para un golpe recibido y para
  los demás efectos de la cabina (butaca que vibra, chorro de aire, ventilador).

Cada juego guarda la señal en un sitio distinto, así que hace falta una **ficha por juego**. Las
incluidas están en `GameSignals.BuiltIn`, en formato ini, con la sintaxis explicada en su
comentario: `proceso`, `md5` (versiones del ejecutable para las que vale), `motorN`/`disparoN`/
`golpeN` = `[nivel|cambia|baja|sube] dirección [& máscara]`, `jugandoN` y `jugando` (condiciones:
`dirección [& máscara] [= valor | != valor]`, varias separadas por comas y tienen que cumplirse todas).
La dirección es una expresión en hexadecimal con `base` (dónde está cargado el ejecutable),
`base.Nombre` (la variable que el ejecutable exporta con ese nombre; `Reader.Export` la busca una
vez por proceso en la tabla de exportaciones de la imagen cargada) y `[x]` (el puntero guardado en
x: de 4 bytes si el juego es un programa de 32 bits, de 8 si es de 64; lo dice
`IGameMemory.PointerSize`, que `ProcessMemory` saca de `IsWow64Process`). Se lee un byte; con `:2` o
`:4` detrás de la dirección, un número de 2 bytes o de 4 (el de 4, con signo: una vida que pasa a
-1 cuenta como bajada, y un número con decimales positivo se ordena igual que su entero, así que
`baja x:4` también vale para una vida guardada como `float`). `proceso` admite varios nombres separados por comas. Una sección `[Memoria.Perfil]` en
`TPWiimote.ini` manda sobre la incluida: sirve para probar o corregir una ficha sin recompilar.
Una clave admite varias señales separadas por comas (vale cualquiera).

Estado tras las pruebas del autor con los juegos reales (29 de diciembre de 2026):

- Scarlet Dawn: disparos y golpes confirmados.
- Luigi's Mansion: motor del aspirador y golpe al bajar la vida, confirmados. El aviso de fantasma capturado que conoce U-Shoot (+44/+48 de la
  misma estructura) no saltó en una partida real con capturas y se quitó.
- Deadstorm Pirates, Sailor Zombie, Dark Escape 4D (RPCS3): el arma vibra por bala, confirmado.
  **Ninguno vibra al recibir un golpe**: la cabina no lo hacía (en Deadstorm, cuatro golpes sin
  disparar no cambiaron ni un bit de las salidas) y la vida no se sabe dónde está (U-Shoot tampoco
  la tiene). Para eso habría que localizarla en la memoria de RPCS3, cosa que no está hecha.
- Sailor Zombie y Dark Escape: la butaca vibratoria y el chorro de aire saltan con los sustos del
  juego y hacen vibrar el mando, confirmado y querido por el autor. El ventilador de Dark Escape se
  añadió después con el mismo criterio y está sin probar.
- Time Crisis 4 (PCSX2x6): ficha tomada de U-Shoot (`Game_Pcsx2x6TimeCrisis4.cs`), ver 5.2.
  Confirmada por el autor con el juego real: en una partida, 103 disparos entre las cuatro armas y
  1 golpe, los mismos que contó una lectura externa de la munición y la vida.
- Razing Storm (RPCS3, System 357): ficha tomada de U-Shoot (`Game_S357RazingStorm.cs`): los dos
  bits del arma de cada jugador en 300D043C8 (los demás bits son luces: no se usan) y, como
  condición, el texto "NBGI" de la placa de E/S en 300D044A8. Confirmada por el autor con el juego
  real (262 disparos leídos en una partida). No vibra al recibir golpes: la cabina tampoco lo hacía.
  El perfil de TeknoParrot lo creó a mano Claude a partir del de `GameProfiles` (ruta del juego,
  Input API RawInput, escala 300 y teclas T/S), porque el autor lo pidió así.

Tanda del 29 de diciembre de 2026 (diez juegos que el autor dejó comprimidos; fichas tomadas de
U-Shoot 1.5 y, para Time Crisis 5, de DemulShooterX64; el autor probó los diez juegos con mandos
reales el 30 de diciembre de 2026 y dio todos por buenos, tras los arreglos que se cuentan en 6.2 a
6.5 y en 5.2; es lo que se publicó como 1.2.0):

- Solo sirve lo que U-Shoot lee de la memoria tal cual. Lo que U-Shoot saca inyectando código en el
  juego (un "code cave" que apunta el disparo o el golpe en una variable suya) aquí no existe:
  TPWiimote no escribe en el juego. Por eso varios juegos tienen la ficha a medias.
- Time Crisis 3 (`timecrs3`, PCSX2x6): como el 4. Versión TST1 del juego (texto "TST-01A" en
  348D80 de la RAM emulada, comprobado también en la llave del volcado); estado en 3776B8 (1 =
  partida), vida en 187A3C0, munición de las cuatro armas en 187A534 + 4·arma. Las versiones TST2
  y TST3 tienen otros desplazamientos (de `Data/Memory/Pcsx2x6/timecrs3` del zip de U-Shoot): TST2,
  texto en 34B630, estado en 37A138, vida en 187CEC0, munición en 187D034; TST3, texto en 34AB90,
  estado en 3795B8, vida en 187C2C0, munición en 187C434. Van en `[Memoria.timecrs3.TST2]` y
  `[Memoria.timecrs3.TST3]`.
- **Versiones de una ficha.** Además de `[Memoria.Perfil]`, `GameSignals.FromIni` lee todas las secciones
  `[Memoria.Perfil.Versión]` del mismo ini (el del usuario, si tiene la principal; si no, las incluidas).
  Cada una es una `Version` con su `jugando`/`jugandoN` y sus señales; `proceso` y `md5` son los de la
  principal. Las señales de una versión solo se leen si su `jugando` se cumple, así que es ese `jugando`
  (el texto de la versión en memoria) el que elige. El resumen del registro solo cuenta la versión que
  se vio cargada y antepone su nombre ("TST2 disparo1 12").
- Time Crisis 5 (`TC5`, proceso `TimeCrisisGame-Win64-Shipping`, MD5 del volcado original): el
  arma alterna los bits C0 de base+18609B8 con cada bala (igual que System 357; el byte siguiente
  son luces). DemulShooter dice que eso solo se mueve con el JVS emulado, así que la ficha añade,
  por si acaso, la bajada de la munición (cadena de punteros desde base+185BE18; +170 munición,
  +10 vida). Si las dos cosas funcionan cada bala avisa dos veces, que no se nota.
- Too Spicy (`2SpicyElf2`) y Terminator Salvation (`Terminator`) van con ElfLdr2: el ELF de Linux
  se carga dentro de `BudgieLoader.exe` (32 bits) en sus direcciones de siempre (08xxxxxx), así que
  las direcciones son absolutas, sin `base`. El ejecutable del proceso es el cargador y su MD5 no
  dice nada del juego: en vez de `md5`, la ficha exige en `jugando` los tres bytes de código que
  U-Shoot usa para saber que el juego ha cargado (82EFC63 = B8 30 24 en Too Spicy; 811F6A0 = 83 2C
  B5 en Terminator 1.25). Too Spicy: bit 40 de las salidas ([A89F944]) = retroceso; vida en
  [867B10C]+78. Terminator: no hay salida de retroceso (U-Shoot lo dice: TeknoParrot no emula la
  placa del arma); disparo = baja la munición (88DBF68 + 14·jugador), golpe = baja la vida. Las
  armas de munición infinita (5, 8 y 9, que U-Shoot resuelve inyectando) no avisan.
- Haunted Museum (`HauntedMuseum`, game.exe 1.00 JPN) y Haunted Museum II (`HauntedMuseumII`; su
  game.exe es el del volcado "Fright Fear Land": el texto "golng" está en el RVA 3093A4 y valen
  los desplazamientos de `264d671b….cfg`): bits de motor del arma (y, en el II, de retroceso) de
  las salidas, y la vida, un `float`, con `baja …:4`. El retroceso del primero es por inyección.
- Castlevania (`Castlevania`, HCV.exe): la cabina solo tiene luces. Golpe = baja la vida (10000 =
  sin partida, de ahí la condición `!= 2710`); disparo = baja la munición del arma secundaria. El
  látigo vibra por botón: `[Vibracion.Castlevania] origen = ambos`.
- Lethal Enforcers 3 (`LethalEnforcers3`): retroceso y altavoz de graves son por inyección; solo
  se lee el golpe (vida en [base+2945C8+4·jugador]+6C). También con `origen = ambos`.
- Jurassic Park (`JurassicPark`) y Point Blank X (`PointBlankX`): sin ficha. En Jurassic Park
  disparo y golpe salen de código inyectado y la vida está en una lista enlazada; Point Blank X es
  de Unity y U-Shoot/DemulShooter lo hacen con un complemento dentro del juego. Vibran por botón.
- Con `origen = ambos` no se cuenta el aviso de "60 pulsaciones sin señal" (los botones ya vibran).
- Perfiles de TeknoParrot creados a mano igual que el de Razing Storm (copia de `GameProfiles`,
  `ProfileName`, `GamePath`, RawInput, teclas T/S), con pantalla completa donde venía en ventana y
  la mirilla de TeknoParrot activada en los que no dibujan la suya (o no se sabe).
- TeknoParrot guarda al revés el botón "Action" de Haunted Museum I y II (`ExtensionOne17/18`:
  activo al soltar). No es cosa de TPWiimote; las pruebas lo muestran como "(al soltar)".

**Antes de investigar un juego a mano, mirar si U-Shoot o DemulShooter ya lo tienen**: sus fuentes
(`U-Shoot/Games/Game_*.cs`, `DemulShooter/Games/Game_*.cs`) traen las direcciones de munición, vida
y salidas de más de cien juegos. Con Time Crisis 4 se perdió una tarde desensamblando el emulador
cuando la ficha ya estaba hecha.

Para investigar un juego nuevo hubo durante las pruebas una clave `observa = dirección, bytes`,
que contaba qué bits cambiaban en un trozo de memoria y lo dejaba en el registro, y un historial
acumulado de sesiones. El autor pidió quitar del programa todo lo que fuese medición o prueba, y
se quitó; si vuelve a hacer falta, está en el historial de git (commits `257f590` a `6b12d8d`).

Cómo se usa en `TpBridge`:

- `BeginSession` busca la ficha; `WatchSignals` (desde `Poll`) localiza el proceso por nombre en un
  hilo del pool (no puede retrasar a los mandos), comprueba el MD5 y engancha. `OpenGame` es el
  punto donde las pruebas ponen una memoria simulada.
- `OnWiimote` llama a `GameSignals.Sample` (lee como mucho cada 3 ms) y aplica la vibración. Mientras
  la señal está enganchada manda el juego y los botones dejan de vibrar (`origen = ambos` suma las
  dos cosas).
- Reservas, todas automáticas: hasta localizar el proceso vibra por botón; si el ejecutable no es
  la versión de la ficha, no se lee y vibra por botón; si tras 60 pulsaciones el juego no ha dado
  ninguna señal, se avisa y vuelve al botón (y si la señal aparece después, vuelve a mandar el
  juego); si el proceso muere, se suelta.
- La señal del juego hace vibrar el mando siempre que el juego tenga el foco, se esté usando ese
  mando o no. Hubo un filtro que "dormía" los mandos sin tocar 15 s (para que no vibrasen sobre la
  mesa con la demostración del juego): hizo que el autor no notara los golpes cuando esperaba sin
  disparar, y **el autor pidió quitarlo del todo** (29-dic-2026). No volver a ponerlo.
- Al terminar la sesión queda en el registro un resumen ("Señal de vibración del juego en esta
  sesión: motor1 14 veces (12.3 s); golpe1 5..."): es lo que hay que mirar para
  saber si una ficha funciona.

### 5.2 Time Crisis 4 y el emulador PCSX2x6 (cores\pcsx2x6)

TeknoParrot ejecuta los juegos de Namco System 246/256 con un PCSX2 modificado (PCSX2x6). La
entrada le llega por la misma memoria compartida `TeknoParrot_JvsState` que al resto, así que el
puente de TPWiimote sirve sin cambios; solo hizo falta `[Botones.timecrs4]` (el perfil llama
"Gun Trigger" y "Foot Pedal" a sus botones, sin número de jugador). Averiguado el 29-dic-2026 con
`pcsx2-qtx64-avx2.exe` (MD5 312fcf7b3644b00a553b3ee83454976f), desensamblándolo:

- El modo de entrada sale de la clave `jvsmode` de `[data]` del `.acgame` y, si falta, de la base
  de juegos del emulador. Al autor no se le activó solo: sin `jvsmode=lightgun` el emulador ni lee
  la posición de la pistola ni dibuja la mira. Cuando se activa, deja en `logs\emulog.txt` la línea
  "ACGAME: jvsmode=lightgun -> GunCon2 on USB1+USB2".
- La mira la dibuja el emulador en modo pistola: `TeknoParrot\crosshairs\P1.png` (relativo a la
  carpeta del emulador) si existe, y una propia si no.
- Lo que exige cada juego (ficheros y nombres) está en `GameDiscovery\catalog.json` de TeknoParrot;
  la plantilla del `.acgame`, en `cores\pcsx2x6\utils`. La carpeta de datos del emulador es
  `cores\pcsx2x6\TeknoParrot` (bios, inis, logs, memcards).
- **Las salidas JVS no sirven para la vibración.** `do_jvs_packet` (RVA 2B10D0) acepta la orden
  JVS 0x32 (salidas) y descarta sus datos. El paquete que manda el juego queda en un búfer fijo
  (RVA D102CB y D103CB, 256 bytes: E0, destino, longitud, órdenes, suma), pero en una partida real
  con disparos el paquete de cada fotograma fue siempre el mismo (salidas `00 A0`): el retroceso
  no va ahí.
- **La ficha `[Memoria.timecrs4]` lee la RAM de la consola emulada**, como hace U-Shoot. El
  emulador exporta la variable `EEmem` (y `IOPmem`, `VUmem`): un puntero a la RAM de la PS2 dentro
  de su proceso. Por eso la ficha usa `[base.EEmem]+desplazamiento` y no lleva `md5`: no depende
  de la versión del emulador (TeknoParrot lo actualiza a menudo), ni de si se usa
  `pcsx2-qtx64-avx2.exe` o `pcsx2-qtx64.exe`, cuyas direcciones difieren. Desplazamientos de
  U-Shoot para la versión TSF100 del juego: texto "TSF100" en 5ABEC0, estado en 5ACB58 (0 título,
  1 demostración, 3 partida, 11 continuar), vida en A6D854, arma en A6D9E4, munición de las cuatro
  armas en A6D9C4 + 4·arma, créditos en C1E13C, luces en C1E160. U-Shoot tampoco conoce una salida
  de retroceso: da un disparo por cada bala que baja la munición y un golpe cuando baja la vida, y
  así lo hace la ficha (con las condiciones `jugando`: texto TSF100 y estado 3). Si en algún tramo
  el juego no gasta munición, ahí el mando no vibrará.

Time Crisis 3 (System 246, `timecrs3`) se montó igual a partir de su set de MAME (`timecrs3.zip` +
`tst1dvd0.chd`): `NM00012.acgame` con `platform=246`, `media=DVD` y `jvsmode=lightgun`; en
`NM00012\`, el CHD renombrado a `NM00012.chd`, la llave `NM00012.ps2` (tarjeta de memoria de PCSX2
hecha con `tst1vera.ic002`, 512 bytes por página, más los 16 de `tst1vera_spr.ic002`) y
`proverb.elf` (el `bin/NM00012/boot.elf` de proverb 1.0.4). La documentación del `.acgame` está en
https://ps2homebrew-arcade.github.io/pcsx2x6/game_config/ .

Idioma de Time Crisis 3: lo decide la llave, no el disco. MAME tiene tres juegos con el mismo DVD
(`tst1dvd0`): `timecrs3` (TST1, Japón: la instalada, sin opción de idioma), `timecrs3e` (TST2 Ver. A,
exportación, inglés) y `timecrs3u` (TST3 Ver. A, EE. UU.). Para cambiar de versión basta convertir la
llave nueva (`tst2vera.ic002` o `tst3vera.ic002` + su `_spr`) a `NM00012.ps2` como se hizo con la TST1.
Ojo: cada versión tiene otros desplazamientos de memoria (la ficha `[Memoria]` lleva las tres) y la SRAM
lleva el nombre de la versión, así que el juego la reinicia.
Desde el 30-dic-2026 la instalada es la TST2 (a petición del autor, que la quería en español): las dos
occidentales traen en el menú de servicio LANGUAGE = ENG / FRA / SPA / GER, la japonesa no. El autor solo
quiere esta versión: no se guardan las llaves de las otras ni copias de la `sram.bin` (se guardaron y
pidió quitarlas; no volver a dejar copias de reserva ni versiones alternativas sin que las pida).

Puntería de Time Crisis 3 (resuelto el 30-dic-2026). La mira la dibuja el emulador donde apunta el
mando, pero el juego dispara según su propia calibración de pistola, que recién creada la `sram.bin` es
la de fábrica (de otra placa: 490,195 / 245,135 / 725,130 / 680,230 / 300,225) y desvía los disparos.
No es la resolución.
- TeknoParrot escribe en `TeknoParrot_JvsState` (Pcsx2x6Pipe) los octetos 13 = ~Y y 14 = ~X del
  jugador 1 (8 bits por eje). El emulador (función en RVA 2B2040 de `pcsx2-qtx64-avx2.exe`, rama de
  `NM00012`) responde a la orden JVS de posición con X = 16053 + 660·fx e Y = 16273 + 220·fy,
  truncados (fx, fy de 0 a 1). Son las constantes `screenPosXform` de `timecrs3.arcadedef` del emulador
  Play!, no las del PCSX2x6 público (que da 0..640 x 0..448 con la Y de abajo arriba).
- El juego guarda en `sram.bin` la lectura en bruto de cinco cruces: bloque desde el octeto 4
  ("TST-0nA " + ajustes; el idioma también va aquí), puntos en 0xD8 (cinco pares de 16 bits: centro,
  arriba-izquierda, arriba-derecha, abajo-derecha, abajo-izquierda), suma de los octetos 0x04..0x18F en
  0x190 (32 bits) y segunda copia idéntica del bloque desde 0x194 con su suma en 0x320. Mismo formato en
  TST1 y TST2.
- Las cruces están en (510,125), (145,205), (880,205), (880,45) y (145,45) de un espacio de 1024x256 con
  la Y de abajo arriba (tabla en 2C5454+14h de la RAM de la TST1, detrás de la de fábrica). Por tanto la
  calibración exacta es X = int(16053 + 660·x/1024), Y = int(16273 + 220·(1 − y/256)):
  16381,16385 / 16146,16316 / 16620,16316 / 16620,16454 / 16146,16454. Comprobado con la calibración
  que hizo el autor a mano en el menú de servicio (Test > I/O TEST > GUN INITIALIZE > Service y un
  disparo a cada cruz): sus diez valores coincidían con esos, salvo cuatro que se iban una unidad.
- Escrito a mano (un guion de un solo uso, no lo hace TPWiimote) en `NM00012\sram.bin` (TST2, la
  instalada, con el idioma ya en español). No hay copia: si esa `sram.bin` se pierde, el juego crea una
  de fábrica (inglés y disparos desviados) y hay que volver a poner el idioma en el menú de servicio y
  escribir estos mismos valores (o calibrar a mano con GUN INITIALIZE).
- Dos jugadores: la máquina es de un jugador por pantalla y se enlazan dos (opciones SOLO/LINK y CABINET
  del menú de servicio; TeknoParrot tiene "Cabinet Id" en el perfil). En una sola pantalla no hay
  jugador 2; el emulador solo rellena la posición del jugador 1 en este juego.

## 6. Escalado de pantalla (src/Core/Scaling.cs)

Problema: hay juegos que solo dibujan a un tamaño fijo y no tienen opción de resolución (Luigi's
Mansion Arcade: 1920x1080). En una pantalla 4K salen en una esquina ocupando un cuarto y, además,
no responden a los controles.

Causa: TeknoParrot, en cada lanzamiento, escribe la capa de compatibilidad `~ HIGHDPIAWARE` en
`HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers` para el ejecutable del
juego **y para su cargador** (`cores\TeknoParrot\BudgieLoader.exe`). Las capas se heredan a los
procesos hijos (variable `__COMPAT_LAYER`) y, si coinciden `HIGHDPIAWARE` y `DPIUNAWARE`, gana
`HIGHDPIAWARE`. Por eso poner `DPIUNAWARE` a mano no sirve: TeknoParrot lo pisa en cada arranque.

Solución (`ScalingGuard`), para los perfiles con `escalado = windows`: dejar las dos marcas en
`~ DPIUNAWARE` después de que TeknoParrot las escriba y antes de que lance el cargador. Con eso
Windows escala el juego (hace falta la escala de Windows al 200 % en 4K) y el juego cree estar en
una pantalla de 1920x1080. Dos mecanismos:

1. Enganche exacto (`HookLaunch`): TeknoParrot, entre escribir las marcas y lanzar el proceso, apunta
   el nombre del cargador en `GameWindowTracker.ProcessNames` (un `HashSet<string>` estático). Se le
   cambia a ese conjunto el comparador (campo privado `_comparer` de `HashSet<T>`) por uno propio
   que, al calcular el hash, llama a `Apply()`. Así la corrección ocurre en el hilo de TeknoParrot,
   en el momento justo. Depende de internos de TeknoParrot y de .NET 8.
2. Respaldo: `RegNotifyChangeKeyValue` sobre la clave, en un hilo propio (reacciona en ~1 ms, pero es
   una carrera).

La marca del cargador solo se toca en los 3 segundos siguientes al lanzamiento de uno de esos
juegos; TeknoParrot la repone en cada lanzamiento, así que los demás juegos no se enteran. No hace
falta ninguna clave de registro previa ni ningún .bat: es automático en cada arranque.

Al coger el foco el juego, el registro dice cómo ha quedado: "Ventana del juego: 3840x2160 en una
pantalla de 3840x2160; la escala Windows" o "el juego dibuja a su tamaño real".

### 6.1 Lo que se probó y no vale: `interfaz = ANCHOxALTO` (retirado)

Haunted Museum I y II leen de un fichero junto al ejecutable (`MUSEUM.INI`, `HAUNTED2.INI`) tres
tamaños: `SCREEN_*` (ventana), `RENDER_*3D` (el 3D) y `RENDER_WIDTH`/`RENDER_HEIGHT`, el lienzo de la
interfaz. TeknoParrot lo reescribe en cada arranque (`GameLaunchArguments.WriteTaitoGunIni`) con la
resolución del perfil para los tres, y a más de 1280x720 la interfaz sale pequeña y descolocada. Se
probó (30-dic-2026) a devolver solo el lienzo a 1280x720 desde el enganche de lanzamiento: el juego NO
estira ese lienzo, pinta una segunda imagen del juego de 1280x720 en la esquina superior izquierda,
encima de la de pantalla completa, y queda injugable. Retirado del todo; no volver a intentarlo por el
fichero de configuración. Para estos juegos, 1280x720.

### 6.2 Cosas de estos juegos que no son de TPWiimote (para no volver a buscarlas)

- **Haunted Museum II, "SOUND ERROR" dos veces al arrancar.** El ejecutable hace
  `GetFileAttributesA(".\data") == 0x10` (exactamente "directorio") y, si no, `SetCurrentDirectory("..")`.
  En un disco con la indización desactivada las carpetas nuevas llevan además el atributo 0x2000
  (no indizar): el juego se va a la carpeta de arriba, no encuentra `HAUNTED2.INI` y arranca con los
  valores por defecto: región J, 1024x768 y voces en japonés, que el volcado USA no trae (de ahí el
  error; el código 3 lo pone la carga de los `.csb`). Deja además `HAUNTED20.CFG` y `mubk1.dat` en la
  carpeta de arriba. Arreglo: quitar el atributo a `data` (hecho a mano en la instalación del autor;
  también a `data` y `data\sounde` de Haunted Museum I, que tiene las mismas comprobaciones).
- **Haunted Museum, mirilla de TeknoParrot desviada.** TeknoParrot emula la placa de pistolas; el
  juego pasa esas lecturas por su calibración de 5 puntos (`c11x`..`c15y` del `.CFG`, con `c1f = 1` y
  valores de fábrica que no forman un rectángulo), y la mirilla de TeknoParrot supone una relación
  lineal. Se corrige calibrando en el menú de servicio con la mirilla de TeknoParrot como referencia.
  Con `c1f = 0` el juego toma las lecturas tal cual, como píxeles: no sirve.
  Detalle (función 0x49e580 de `game.exe`): lecturas de 0 a 0x4000 por eje; dianas al 20 %, 50 % y 80 %
  de la pantalla; `c11` = arriba-izquierda, `c12` = abajo-derecha, `c13` = abajo-izquierda, `c14` =
  arriba-derecha, `c15` = centro; por eje se promedian las dos dianas de cada lado. TeknoParrot manda
  lectura = byte × 16384 / 255 (confirmado con la calibración que hizo el autor a mano: 3276, 13107 y
  8192 ± 1 paso), así que la calibración exacta es `c?1` = (3276, 3276), `c?2` = (13107, 13107),
  `c?3` = (3276, 13107), `c?4` = (13107, 3276), `c?5` = (8192, 8192). Se puede escribir en
  `OpenParrot\HM0.CFG` y `HM1.CFG` (las dos copias, iguales); cada una lleva al lado un `.CRC` de 4 bytes
  = CRC-32 (zlib) del `.CFG`, en little-endian. Hecho así para los dos jugadores en la instalación del autor (comprobado por él: mejor que a mano), y
  también en Haunted Museum II (`HM20.CFG`/`HM21.CFG`, mismo formato y mismos valores).
- **Haunted Museum II, "MOVIE READ_ERROR" y cierre a los 10 s.** Ver 6.3. El cierre es un fallo de
  acceso en `d3d9.dll`/`d3dx9_43.dll` llamado desde `TeknoParrot.dll` ← `Present` del juego (la mirilla de
  TeknoParrot), pero eso es la consecuencia: llega justo al empezar la película de la demo, que no se ha
  podido abrir. No es la mirilla ni el menú de servicio (primera hipótesis, equivocada).
- **Castlevania, pantalla negra con sonido (NVIDIA).** Hace falta DXVK y el juego es de 32 bits; el
  volcado traía `d3d9.dll` de 64 bits (que Windows ignora) y la de 32 como `d3d9.dll.original`.
  Confirmado por el autor que con la de 32 bits funciona. A 3840x2160 lo ve "más apagado" que a 1360x768:
  el juego dibuja en SDR en los dos casos (DXVK: R8G8B8A8, sRGB) y el HDR que se ve es el Auto HDR de
  Windows; lo que sí cambia en el juego es el resplandor (bloom): sus texturas son 1/4 de la pantalla y el
  desenfoque va en téxeles (`data/fx/function/gaussFilter.fx`), así que a 4K el halo ocupa 2,8 veces menos.
  Sin comprobar cuál de las dos cosas es la que se nota.
- **Point Blank X (Unity 5.1.3, Direct3D 9) se queda minimizado y se cierra solo.** Su
  `..._Data\output_log.txt` lo dice: `HandleD3DDeviceLost` nada más arrancar y, en bucle,
  `D3D device reset failed [invalid call]`. Arranca en pantalla completa exclusiva a 1280x720 (preferencias
  de Unity en `HKCU\Software\com.artoncode\PointBlankRevival`: 1280x720, pantalla completa; son las de
  fábrica), la ventana no está en primer plano en ese momento, pierde el dispositivo y no lo recupera (sin
  comprobar si el `Reset` falla por los recursos de la mirilla de TeknoParrot). Arreglo en prueba
  (30-dic-2026): en `UserProfiles\PointBlankX.xml`, `<CustomArguments>" -popupwindow -screen-fullscreen 0
  -screen-width 3840 -screen-height 2160"</CustomArguments>` (con las comillas: el cargador de TeknoParrot
  quiere los argumentos del juego en uno solo, como hace con sus otros juegos de Unity; sin ellas sale
  con error nada más lanzar; ventana sin bordes a la resolución del
  escritorio; `CustomArguments` es el campo que TeknoParrot conserva del perfil del usuario y añade a la
  línea de órdenes, `ExtraParameters` lo pisa la plantilla). La resolución va escrita a mano: en otra
  pantalla hay que cambiarla.
  Resultado: los argumentos llegan (Unity guarda 3840x2160 en ventana), pero el juego llama él mismo a
  `Screen.SetResolution(1280, 720, pantalla completa, 60 Hz)` y ese `Reset` falla igual ("Couldn't switch
  to requested monitor resolution"). O sea: en este equipo falla CUALQUIER `Reset` del dispositivo, lo que
  apunta a recursos sin soltar de alguien enganchado a Direct3D 9. Sospechosa: la mirilla de TeknoParrot
  (`Crosshair/Enable`, que viene a 0 en la plantilla y se puso a 1 al crear el perfil). Puesta a 0:
  CONFIRMADO, sin la mirilla el juego cambia de modo y arranca (a 1280x720 en pantalla completa
  exclusiva, así que Windows quita el HDR y `HdrKeeper` lo repone al salir). No activar la mirilla de
  TeknoParrot en este juego con el Direct3D 9 de Windows. Los `CustomArguments` se han quitado (no
  servían: el juego llama a `Screen.SetResolution(1280, 720, true, 60)` en `BootSceneController.Start`
  siempre que la pantalla no esté ya a 1280x720).
- **Point Blank X: mirilla.** El juego no trae ninguna que se pueda activar (`GlobalData.isCrosshairVisible`
  no lo pone nadie a `true`; habría que escribir en su memoria, y eso TPWiimote no lo hace). Para poder
  usar la de TeknoParrot, EN PRUEBA (30-dic-2026): `d3d9.dll` de DXVK 2.2 de 32 bits junto al ejecutable
  (el mismo fichero que usa Castlevania en `HCV_APP`) y `Crosshair/Enable` = 1. Razón: esa versión de DXVK
  no pierde el dispositivo al cambiar de ventana y su `Reset` no exige haber soltado antes los recursos,
  que es justo donde falla el Direct3D 9 de Windows con la mirilla puesta. CONFIRMADO por el autor: la
  mirilla se ve y está bien calibrada. Para deshacerlo: borrar ese `d3d9.dll` y `Crosshair/Enable` = 0.
- **House of the Dead 4 (ElfLdr2): mirilla.** La lee de `p1.png`/`p2.png` en la carpeta del juego (hay copia
  idéntica en `elf\`; se cambian las dos, no se ha mirado cuál lee). Son lienzos de 512x512 con el dibujo
  en el centro. La que traía (trazos negros gruesos, 206 px) le parecía muy gorda al autor: se cambió
  (30-dic-2026) por la fina de los otros juegos (la de 110x111 de Point Blank X / Haunted Museum),
  ampliada a 160 px y centrada en un lienzo de 512x512. La anterior no se conserva (el autor pidió borrarla).
  No se sabe a qué tamaño dibuja el cargador el lienzo: si hay que afinar, se cambia el tamaño del dibujo
  dentro del lienzo, no el del lienzo.
- **Time Crisis 5 (`TC5`): mirilla.** Con `Crosshair / Use Custom = 0` TeknoParrot dibuja una suya que al
  autor le costaba ver. Con `Use Custom = 1` lee `P1.png` (y `P2.png`) de `TC5\Binaries\Win64` (lo dice
  la ayuda de la opción en `GameProfiles\TC5.xml`). Puestas el 30-dic-2026 las finas de los otros juegos
  (las de 110x111 de Point Blank X / Haunted Museum) ampliadas a 165x166, porque el juego va a 3840x2160
  y no se sabe si TeknoParrot escala la imagen (el perfil no tiene opción de escala y sus bibliotecas no
  dejan leerlo); a 1,5x queda como en los juegos a 2560x1440 si no la escala. Tamaño confirmado por el autor.
- **Point Blank X: "Oops! The game crashed" al lanzarlo.** No es un fallo del juego en marcha: es una
  segunda copia que encuentra otra ya abierta (ver 6.5). Las carpetas `2026-12-30_*` que deja junto al
  ejecutable se pueden borrar.
- **Point Blank X: error 21-1 «TICKET DISPENSER DISCONNECTION» con alarma al arrancar.** Es una máquina de
  tiques: `TicketIO` habla por puerto serie con la placa del dispensador y TeknoParrot no la emula. Con
  los datos recién creados el juego supone un dispensador (`Config.ticketDispenserCount` = 1 si falta la
  clave `TICKET_DISPENSER`). La salida prevista por el juego es el menú de operador (interruptor Test →
  TICKET OPTIONS → ENABLE TICKET DISPENSER → OFF, que además es el valor por defecto de ese menú). Se ha
  escrito directamente en `TeknoParrot\F\savedata.bin` y `TeknoParrot\G\savedata.bin` (30-dic-2026, sin
  confirmar aún): cabecera `svd1`, SHA-1 en 0x10..0x23 de `b[:0x10] + b[0x24:]`, tamaño de los datos en
  0x24 y, desde 0x28, un `Hashtable` de BinaryFormatter; se añade la pareja `TICKET_DISPENSER` = `OFF` al
  principio de las matrices de claves y de valores. NO sirve poner `TICKET 0` en
  `..._Data\Setting.ini`: quita el error del arranque, pero al acabar la partida el juego espera a un
  dispensador que no contesta y se queda colgado. Si se pierden los datos guardados, vuelve el error:
  repetir por el menú de operador.
- **Point Blank X: idioma.** El `Setting.ini` del volcado pone `ja-JP` el primero y el logotipo `GBX-JP`,
  y el primero es el que se usa mientras no se elija otro en el menú de operador (OTHER → LANGUAGE /
  TITLE LOGO). A petición del autor (30-dic-2026) el `Setting.ini` queda con `LANGUAGE es-ES,en-US,ja-JP,…`
  y `LOGO PBX,GBX,GBX-CH,GBX-JP`: español y logotipo de Point Blank X por defecto, y los demás siguen
  elegibles en ese menú. El volcado traía solo `GBX-JP` como logotipo.
- **Jurassic Park** dibuja la interfaz para 1360x768; la "resolución personalizada" de TeknoParrot solo
  agranda el 3D. "Enable Outputs" carga OutputBlaster (luces y actuadores de una cabina real), no hace
  falta para nada de esto.

### 6.3 Códec de vídeo que trae el juego (src/Core/Codecs.cs)

Las películas de Haunted Museum II (`data\movie\*.avi`, 800x600 a 60 fps) son Indeo 5 (`IV50`) y el
juego las abre con Video for Windows (`AVIStreamGetFrameOpen`; pide YV12, luego YUY2 y luego el formato
de pantalla). Windows 10/11 ya no trae `ir50_32.dll` ni tiene `vidc.iv50` en `Drivers32`: sale "MOVIE
READ_ERROR" y el juego se cierra al empezar la demo.

El juego trae su `ir50_32.dll` y en cada arranque ejecuta `.\regsvr32.exe /s ir50_32.dll`, pero:

- en la carpeta no viene ningún `regsvr32.exe`;
- `DllRegisterServer` de esa DLL escribe en HKLM, así que solo sale si TeknoParrot corre elevado (con el
  lanzador no lo hace, aunque el perfil diga RequiresAdmin);
- no se puede poner un programa propio con ese nombre: la base de compatibilidad de Windows
  (`sysmain.sdb`) redirige cualquier `regsvr32.exe` ajeno al de `System32` (probado: el nuestro, con ese
  nombre, no llega a ejecutarse).

Lo que sí vale, y no necesita permisos: `msvfw32.dll` busca los códecs primero en
`HKCU\Software\Microsoft\Windows NT\CurrentVersion\Drivers32` y después en HKLM (visto en su código y
comprobado con `ICInfo` desde un proceso de 32 bits). `VideoCodecs.Ensure` se llama al empezar cada
sesión (`TpBridge.BeginSession`): si junto al ejecutable del juego hay un `ir50_32.dll` y `vidc.iv50` no
está apuntado (ni en HKLM de 32 bits ni en HKCU), escribe `vidc.iv50 = ir50_32.dll` en HKCU y lo dice
una vez en el registro ("Vídeo: ..."). Va solo el nombre, sin ruta: `winmm` carga el controlador con
`LoadLibraryEx(..., LOAD_LIBRARY_SEARCH_DEFAULT_DIRS)`, que mira en la carpeta del ejecutable, así que
el juego se puede mover de sitio y el códec solo lo cargan programas que lo lleven en su carpeta. Si el
usuario ya tiene un valor, se respeta. Llega a tiempo: la película se abre segundos después.
Confirmado por el autor (30-dic-2026): con esto Haunted Museum II reproduce sus películas y ya no se
cierra, abriendo TeknoParrot sin administrador.

Las pruebas cambian `VideoCodecs.Key` a una clave propia, para no tocar la de Windows (las sesiones de
prueba recorren los perfiles reales, y el de Haunted Museum II trae la DLL).

Alternativa descartada: recodificar las nueve películas a Cinepak (lo único con compresión que Windows
aún trae para VfW de 32 bits); horas de conversión y peor imagen.

### 6.4 El HDR que Windows quita al cambiar de modo (src/Core/Hdr.cs)

Jurassic Park (ElfLdr2) y otros juegos cambian de verdad el modo de la pantalla (el registro lo dice:
"Ventana del juego: 1360x768 en una pantalla de 1360x768"). Con el HDR de Windows activado en el
escritorio (3840x2160 a 120 Hz en el equipo del autor), al salir del juego el HDR queda desactivado y hay
que volver a ponerlo a mano. Pasa siempre con ese juego; también pasó con Castlevania cuando se probó
DXVK en modo exclusivo. No se ha averiguado qué hace Windows por dentro, solo el efecto.

El cargador de esos juegos (`cores\ElfLdr2\BudgieLoader.exe`) importa `ChangeDisplaySettingsA/ExA`: es un
cambio de modo de los de antes.

`HdrKeeper`: `Begin()` al empezar la sesión apunta qué pantallas tienen el HDR puesto; `End()` al
terminar mira cada 250 ms durante 12 s (la pantalla tarda en volver a su modo) y, en las que lo tenían,
lo admiten y lo tienen quitado, lo vuelve a activar. Como mucho tres veces, y lo dice una vez en el
registro. Si empieza otro juego antes de acabar, lo pendiente se conserva y se repone al terminar ese.
Confirmado por el autor con Jurassic Park (30-dic-2026): al salir conserva el HDR.

**Probado y retirado: reactivar el HDR dentro del juego** (`Keep()` al coger el foco la ventana, con la
opción `[Pantalla.Perfil] hdr = no`). La orden se acepta y el modo 1360x768 dice admitir HDR, pero al
activarlo Windows devuelve la pantalla a la resolución del escritorio: el juego sigue dibujando a
1360x768 y queda en la esquina inferior izquierda, a 1/8 de la pantalla, y sin aspecto de HDR. No volver
a intentarlo: con un juego que cambia el modo por `ChangeDisplaySettings` no hay HDR dentro del juego.
Las únicas salidas serían que el juego no cambie de modo (resolución personalizada de TeknoParrot = la
del escritorio, que en Jurassic Park descoloca la interfaz) o jugarlo en ventana.

Windows: `QueryDisplayConfig` + `DisplayConfigGetDeviceInfo` tipo 15 (`GET_ADVANCED_COLOR_INFO_2`, Windows
11 24H2: bit 4 = admite HDR; `activeColorMode` 2 = la pantalla está en HDR) o, si no existe, tipo 9 (bit
1); para activar, `DisplayConfigSetDeviceInfo` tipo 16 (`SET_HDR_STATE`) y, si falla, tipo 10.

OJO, visto en el equipo del autor (Windows 11 compilación 26300) justo después de salir de Jurassic
Park: tipo 15 daba valor 0xF1, es decir, bit 5 ("HDR activado por el usuario") = 1 pero bit 1 (color
avanzado activo) = 0 y `activeColorMode` = 0 (SDR); tipo 9 daba "activado" = 0. Windows se queda con la
preferencia puesta y la pantalla en SDR. Por eso "activado" se lee de `activeColorMode` y NO del bit 5
(la primera versión miraba el bit 5 y no reponía nada). En ese estado, una sola orden tipo 16 con valor
1 lo devuelve a HDR (0xF3, modo 2); comprobado a mano.

Las pruebas usan pantallas de mentira (`HdrKeeper.Source`); de la de verdad solo leen.

### 6.5 El juego que se queda minimizado al arrancar (src/Core/Front.cs)

Point Blank X tarda unos veinte segundos en abrir su ventana. Para entonces Windows ya no deja que una
ventana nueva se ponga delante de la que se está usando (la de TeknoParrot) y el juego, que pide pantalla
completa, se queda minimizado en la barra de tareas: ni imagen ni sonido, y TeknoParrot no le pasa ni la
mira ni los botones (`HasInputFocus` = false; TeknoParrot solo conoce la ventana del juego cuando es la
que está delante). Fue el primer síntoma que contó el autor ("se queda minimizado y no puedo abrirlo").

Cómo se supo (30-dic-2026): con el juego así, el autor cerró TeknoParrot (el juego sigue abierto,
huérfano), lo abrió otra vez y volvió a lanzar. La segunda copia del juego vio la primera (Unity, "Force
Single Instance": mutex `...-SingleInstanceMutex-...`), la sacó al frente con `IsIconic` → `ShowWindow(
SW_RESTORE)` → `SetForegroundWindow` y, al ir a decir "Player is already running", falló en su propia
rutina de mensajes (puntero nulo en 0x439b62): de ahí la ventana "Oops! The game crashed" y la carpeta
`2026-12-30_hhmmss` junto al ejecutable. O sea: ese aviso = el juego ya estaba abierto. Y la primera
copia, una vez delante, funcionó perfectamente.

`GameFront.Bring` hace lo mismo que hizo esa segunda copia, sin lanzar nada: busca la ventana principal
del proceso del juego, la restaura si está minimizada y la trae al frente. El proceso es el que TeknoParrot
ha lanzado (`GameWindowTracker.GameProcessId`, estático y público en TeknoParrotUi.Common; opcional) y, si
no se sabe, el del nombre del `.exe` del perfil. Lo primero hace falta para los juegos que arrancan con un
cargador (ElfLdr2: el proceso es `BudgieLoader.exe` y el perfil apunta a un ELF). `TpBridge.WatchFront` lo llama (en otro hilo) cada 2 s desde los 15 s de partida y hasta los
3 min, mientras el juego no haya estado delante ni una vez; se hace una sola vez por partida. Solo actúa
si la ventana que hay delante es del propio TeknoParrot (o no hay ninguna): a otro programa no se le quita
el sitio, y además Windows solo deja traer ventanas al frente al proceso que está delante, que es
justo TeknoParrot, donde vive el gancho.
Registro: "Ventana: el juego se había quedado minimizado al arrancar; se ha traído al frente".
Confirmado por el autor con Point Blank X (30-dic-2026).

El aviso de "la ventana del juego no está en primer plano" dice además qué hay delante
(`GameFront.InFront`): el programa y el título de la ventana, "(el propio TeknoParrot)" o "(es del juego,
pero TeknoParrot no la toma por su ventana)". Se añadió por Terminator Salvation (ElfLdr2, mismo
`RawThrillsGUN` que Jurassic Park): en su primera prueba TeknoParrot no vio su ventana delante en toda la
partida y descartó mira y botones, y con el registro de entonces no se podía saber qué había delante.
Con el proceso tomado de TeknoParrot, `Bring` ya vale también para él. Confirmado (30-dic-2026): delante
estaba TeknoParrotUi, el juego abrió su ventana a los 41 s, se trajo al frente y a partir de ahí todo bien.
Es norma general: se aplica a cualquier juego lanzado con TPWiimote cargado, sin lista de juegos. Las pruebas usan un escritorio de mentira (`GameFront.Source`).

## 7. Estructura del código

```
src/Launcher/Launcher.cs      TeknoParrotWiimote.exe
src/Hook/StartupHook.cs       punto de entrada dentro de TeknoParrotUi
src/Hook/TpBridge.cs          puente con TeknoParrot (sesiones, botones, puntero, vibración, foco)
src/Core/Bt/                  adaptador WinUSB, HCI/L2CAP, emparejamientos
src/Core/Wii/                 mando y puntero
src/Core/Config.cs            ini, reglas de botones y de vibración, texto por defecto
src/Core/Scaling.cs           escalado de pantalla
src/Core/Codecs.cs            códec de vídeo que trae el juego (Indeo 5), apuntado por usuario
src/Core/Hdr.cs               repone el HDR de Windows al salir de un juego que cambia el modo
src/Core/Front.cs             trae al frente al juego que se queda minimizado al arrancar
src/Core/GameSignals.cs       vibración marcada por el juego: fichas, lectura de memoria, señales
src/Core/Util.cs              registro (Log), reloj, ini, direcciones Bluetooth
src/Tool/Program.cs           TPWiimote.exe: prueba en vivo, emparejar (S), calibrar (C), vibración (V);
                              "TPWiimote.exe adaptadores" lista lo que ve; "calibrar" entra calibrando
src/Tests/                    pruebas automáticas (adaptador y mandos simulados)
src/FakeTp/                   un TeknoParrotUi.exe de pega (no contiene nada de TeknoParrot) para
                              probar la cadena lanzador -> hook
LEEME.txt                     manual de usuario (se copia a dist)
compilar.cmd                  compila todo y deja lo instalable en dist\
probar.sh                     compila y ejecuta las pruebas (Git Bash)
```

`src/Core` se compila dentro de cada proyecto (no es una DLL aparte): el hook tiene que ser un único
fichero sin dependencias, porque se carga dentro de un proceso ajeno.

## 8. Compilar, probar e instalar

Hace falta el SDK de .NET 8 (https://dotnet.microsoft.com/download/dotnet/8.0; vale la versión en
zip, sin instalar) y Windows (el lanzador usa el `csc.exe` de .NET Framework, que viene con Windows).

```
compilar.cmd                          deja dist\ con todo lo instalable
set DOTNET_EXE=C:\ruta\dotnet.exe     si dotnet no está en el PATH
```

Pruebas (Git Bash):

```
sh probar.sh 1                                   solo con simulación
sh probar.sh 3 "D:/ruta/a/Teknoparrot"           además contra la TeknoParrotUi.Common.dll real, 3 veces
```

El segundo argumento es la carpeta de un TeknoParrot instalado. Las pruebas **no abren TeknoParrot
ni tocan sus ficheros**: cargan su DLL, copian los perfiles de `UserProfiles` a una carpeta de
trabajo y recorren todos los perfiles con pistola. Tiene que salir "TODO BIEN: N comprobaciones"
(267 en la última versión, con los diecinueve perfiles que tiene el autor en TeknoParrot). Son sensibles al tiempo: repetir varias veces antes de dar algo por bueno.
La de "LuigisMansion: un toque corto de A da un solo pulso" falla de vez en cuando: el toque dura 30 ms y el Bluetooth simulado solo atiende cada ~16 ms.
La salida completa queda en `.pruebas/trabajo.out`.

`src/Tests/FakeBluetooth.cs` simula el adaptador y los mandos a nivel de paquetes HCI, así que se
prueba la pila Bluetooth entera sin hardware. `TpHarness.cs` monta una sesión de TeknoParrot falsa
sobre la DLL real.

Instalar: copiar el contenido de `dist\` a `<TeknoParrot>\Wiimote\` (sin pisar `TPWiimote.ini` ni
`emparejamientos-*.bin` del usuario). Si TeknoParrot está abierto, `TPWiimote.Hook.dll` está en uso:
se puede renombrar (por ejemplo a `TPWiimote.Hook.anterior.dll`) y copiar la nueva; vale al reabrir
TeknoParrot. Si se añade una opción nueva al ini por defecto, añadirla también a mano al ini ya
instalado: el fichero existente no se regenera.

## 9. Diagnóstico

Todo queda en `Wiimote\TPWiimote.log` (el de la vez anterior, en `TPWiimote.anterior.log`). Al
empezar cada juego se anota el reparto de botones de cada mando, los botones del juego que quedan
libres, la vibración, el escalado y, si se ha apuntado, el códec de vídeo del juego; después, cuándo coge y pierde el foco la ventana del juego.
`registro_detallado = 1` añade cada pulsación.

Cosas ya aprendidas, para no repetirlas:

- Los procesos sin manifiesto de alta resolución ven una pantalla 4K al 200 % como 1920x1080. No
  fiarse del tamaño de pantalla que diga una herramienta de consola.
- TeknoParrot solo acepta mira y botones con la ventana del juego en primer plano.
- El perfil de TeknoParrot manda: si un botón no existe con ese nombre en el juego, la regla no
  hace nada (se ve en "Botones del juego sin asignar").
- Luigi's Mansion escribe la X de la pistola en `AnalogBytes[2]` y la Y en `[0]`; lo resuelve
  TeknoParrot, pero en las pruebas hay que marcar `_isLuigisMansion` en el oyente.

## 10. Criterios del autor (respetarlos)

- No tocar ningún fichero de TeknoParrot, ni de Cemu, ni de Dolphin (de estos dos solo se lee).
- El botón A no vibra, para poder disparar sin vibración en los juegos de dos gatillos. Excepción:
  Luigi's Mansion, donde vibran A (aspiradora) y B (destello).
- Agitar el mando recarga en todo juego que tenga botón de recarga.
- En la memoria de los juegos solo se lee. Nada de inyectar código ni de escribir en ellos.
- Todo lo que la máquina mande a sus actuadores (vibración del arma, butaca, aire) tiene que llegar
  al mando como vibración, en todos los juegos donde se sepa leerlo.
- Mientras se juega no se lee ni se apunta nada que no haga falta para jugar: nada de mediciones,
  historiales ni lecturas de prueba en el programa instalado. Las pruebas automáticas viven aparte
  (`src/Tests`) y no forman parte de lo que se instala.
- La vibración que pide el juego llega siempre al mando; sin filtros de "mando sin usar".
- Nada de pasos manuales para el usuario (claves de registro, .bat): lo que haga falta lo hace el
  añadido solo, y todo tiene que seguir siendo portable dentro de la carpeta `Wiimote`.
- Las pruebas con juegos reales las hace el autor; quien desarrolle prepara la versión y dice qué
  mirar en el registro.
- En las carpetas de los juegos solo queda lo que el juego usa: nada de copias de reserva, versiones
  alternativas ni ficheros de ajustes anteriores "por si acaso", salvo que el autor los pida.

## 11. Ideas pendientes

- Sección `[Pantalla]` con cambio temporal de modo de pantalla (por ejemplo a 60 Hz) para juegos que
  lo necesiten; no ha hecho falta todavía.
- Textos en inglés (ahora todo está en castellano).
- Soporte de accesorios (Nunchuk) o de mandos con MotionPlus integrado como giroscopio: no se usa.
