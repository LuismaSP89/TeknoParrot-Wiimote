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
  siga activa (como mucho `GameSignals.HitHoldMs`, un segundo).

Cada juego guarda la señal en un sitio distinto, así que hace falta una **ficha por juego**. Las
incluidas están en `GameSignals.BuiltIn`, en formato ini, con la sintaxis explicada en su
comentario: `proceso`, `md5` (versiones del ejecutable para las que vale), `motorN`/`disparoN`/
`golpeN` = `[nivel|cambia|baja|sube] dirección [& máscara]`, `jugandoN` y `jugando` (condiciones).
La dirección es una expresión en hexadecimal con `base` (dónde está cargado el ejecutable) y
`[x]` (puntero de 64 bits guardado en x); se lee un byte. Una sección `[Memoria.Perfil]` en
`TPWiimote.ini` manda sobre la incluida: sirve para probar o corregir una ficha sin recompilar.
Una clave admite varias señales separadas por comas (vale cualquiera).

Para investigar un juego sin herramientas externas está `observa = dirección, bytes`: cuenta qué
bits cambian en ese trozo de memoria y al cerrar el juego deja en el registro la línea "Memoria
observada (byte, bit x veces que ha cambiado)". Pidiendo al usuario una partida concreta ("deja que
te golpeen tres veces sin disparar") se ve qué bit corresponde a qué.

Estado de los golpes (29 de diciembre de 2026, tras las pruebas del autor): Scarlet Dawn, confirmado
(la vida que baja). En los tres de RPCS3 no se sabe dónde está la vida (ni U-Shoot lo sabe): en
Sailor Zombie y Dark Escape se usan como golpe la butaca vibratoria y el chorro de aire de la
cabina, **sin confirmar**; en Deadstorm Pirates solo se conoce el arma y la ficha lleva un `observa`
para averiguar más. En Luigi's Mansion el aviso de fantasma capturado (+44/+48) no saltó en una
partida real con capturas; se ha añadido la vida que baja y un `observa` de esa estructura.

Fichas actuales (diciembre de 2026): `LuigisMansion`, `HOTDSD` (solo la versión SDET), y los tres de
System 357 sobre RPCS3 (`DSPS`, `AKB48`, `DarkEscape4D`; ahí las direcciones son de la memoria de
la consola emulada, que RPCS3 coloca a partir de 0x300000000, y no dependen de la versión de
rpcs3.exe). Las direcciones salen de DemulShooter y de su sucesor U-Shoot, de argonlefou
(U-Shoot es GPL-3.0: **se toman las direcciones como dato y se cita, no se copia código**).

Para añadir un juego: mirar si U-Shoot lo tiene (`U-Shoot/Games/Game_*.cs`, método
`UpdateOutputValues`) y pasar a una ficha lo que lea **sin inyectar código**. Lo que U-Shoot saca
con "code caves" (código inyectado en el juego: por ejemplo el retroceso de Silent Hill) aquí no se
puede usar. Pendientes conocidos: Silent Hill (solo sería legible la vida, es un `float` tras
punteros de 32 bits, que el lector actual no sabe leer) y House of the Dead 4 (el `hod4Mn_HD.elf`
del autor no es ninguna de las revisiones que U-Shoot conoce).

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
- Un mando que lleva 15 s sin tocarse ni moverse no vibra: evita que vibre sobre la mesa con la
  demostración del juego. Sin foco tampoco. "Moverse" es que cambie la inclinación (acelerómetro) o
  la mira; mientras el motor está encendido no se mira, para que no se mantenga despierto a sí
  mismo. (Al principio solo contaban los botones, y quien esperaba un golpe sin disparar no lo
  notaba: así se perdió una prueba.)
- Cada golpe que da el juego se apunta en el registro con su hora ("Señal del juego: golpe para el
  mando N", y por qué no vibra si no vibra): sirve para cotejarlo con lo que cuenta el jugador.
- Al cerrar, el resumen se añade también a `TPWiimote-historial.log`, que se va acumulando.
- Al terminar la sesión queda en el registro un resumen ("Señal de vibración del juego en esta
  sesión: motor1 14 veces (12,3 s, valor más alto 8); golpe1 5..."): es lo que hay que mirar para
  saber si una ficha funciona.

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

## 7. Estructura del código

```
src/Launcher/Launcher.cs      TeknoParrotWiimote.exe
src/Hook/StartupHook.cs       punto de entrada dentro de TeknoParrotUi
src/Hook/TpBridge.cs          puente con TeknoParrot (sesiones, botones, puntero, vibración, foco)
src/Core/Bt/                  adaptador WinUSB, HCI/L2CAP, emparejamientos
src/Core/Wii/                 mando y puntero
src/Core/Config.cs            ini, reglas de botones y de vibración, texto por defecto
src/Core/Scaling.cs           escalado de pantalla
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
(158 en la última versión). Son sensibles al tiempo: repetir varias veces antes de dar algo por bueno.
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
libres, la vibración y el escalado; después, cuándo coge y pierde el foco la ventana del juego.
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
- Nada de pasos manuales para el usuario (claves de registro, .bat): lo que haga falta lo hace el
  añadido solo, y todo tiene que seguir siendo portable dentro de la carpeta `Wiimote`.
- Las pruebas con juegos reales las hace el autor; quien desarrolle prepara la versión y dice qué
  mirar en el registro.

## 11. Ideas pendientes

- Sección `[Pantalla]` con cambio temporal de modo de pantalla (por ejemplo a 60 Hz) para juegos que
  lo necesiten; no ha hecho falta todavía.
- Textos en inglés (ahora todo está en castellano).
- Soporte de accesorios (Nunchuk) o de mandos con MotionPlus integrado como giroscopio: no se usa.
