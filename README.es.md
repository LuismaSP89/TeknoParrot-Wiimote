# TeknoParrot-Wiimote (TPWiimote)

**Mandos de Wii reales como pistolas en TeknoParrot.** El puntero infrarrojo mueve la mira y los
botones son gatillo, recarga, start, moneda... Hasta 4 mandos, con vibración, recarga agitando el
mando y recarga disparando fuera de la pantalla.

*English: [README.md](README.md)*

Es un añadido no oficial. No modifica ningún fichero de TeknoParrot ni instala drivers: todo vive
en una carpeta `Wiimote` dentro de la carpeta de TeknoParrot. Para quitarlo basta con borrarla.

## Cómo funciona

Los mandos **no** se emparejan con Windows. TPWiimote habla directamente con un adaptador Bluetooth
USB que tenga el driver WinUSB, con una pequeña pila Bluetooth propia. Es el mismo montaje del
"Bluetooth passthrough" de Dolphin y de Cemu: si ya lo tienes funcionando no necesitas nada más, y
los mandos emparejados allí se reconocen solos.

Un lanzador abre TeknoParrot con el añadido cargado dentro (un startup hook de .NET), y el añadido
le entrega la posición de la pistola y los botones por el mismo camino que usa TeknoParrot con el
ratón.

## Qué ofrece

- Puntero infrarrojo como pistola para los jugadores 1 a 4, con una calibración de 4 esquinas que
  sigue siendo exacta te pongas donde te pongas.
- Botones asignados por juego, con los nombres que salen en la pantalla de controles de TeknoParrot.
  Vienen valores para varios juegos y se cambian en un ini.
- Recarga disparando fuera de la pantalla o agitando el mando (acelerómetro).
- Vibración mientras se mantiene el gatillo (ráfagas o pulsos, configurable por juego).
- Vibración marcada por el propio juego donde se conoce su señal: se lee (solo lectura) de la memoria
  del juego, y el mando vibra cuando vibraría el arma de la máquina, y también cuando vibraría su
  butaca o saldría su chorro de aire. De momento Luigi's Mansion Arcade, The House of the Dead:
  Scarlet Dawn, Deadstorm Pirates, Sailor Zombie, Dark Escape 4D, Time Crisis 3, 4 y 5, Razing Storm,
  Too Spicy, Terminator Salvation, Haunted Museum I y II, Castlevania: The Arcade y Lethal
  Enforcers 3; se pueden añadir más juegos con unas líneas en el ini. Una ficha puede llevar varias
  versiones del mismo juego (Time Crisis 3: Japón, exportación y Estados Unidos).
- La cruceta sirve, por ejemplo, de timón en Deadstorm Pirates.
- Arreglo para juegos de resolución fija en pantallas 4K: Luigi's Mansion Arcade sale en una
  esquina a un cuarto de pantalla y no atiende a los controles. TPWiimote hace que Windows lo escale
  a pantalla completa de forma automática, sin claves de registro ni ficheros .bat.
- Si el juego se queda minimizado o detrás de TeknoParrot al arrancar (y entonces TeknoParrot no
  acepta ni la mira ni los botones), lo trae al frente.
- Repone el HDR de Windows al salir de los juegos que cambian el modo de pantalla y lo dejan apagado.
- Haunted Museum II se cierra con "MOVIE READ_ERROR" si falta el códec de vídeo Indeo 5: lo apunta
  para tu usuario al lanzar el juego, sin instalar nada.
- Aprovecha, en solo lectura, los mandos ya emparejados en Cemu y Dolphin con el mismo adaptador.

## Qué hace falta

- Windows 10/11 y TeknoParrot 2.x. Hecho y probado con TeknoParrot 2.0.0.205.
- Un adaptador Bluetooth USB con el driver **WinUSB** (se pone con Zadig, como explica la wiki de
  Dolphin para el "Bluetooth Passthrough"). Probado con el módulo Bluetooth de la propia Wii
  (`057e:0305`). Otros adaptadores que funcionen con el passthrough de Dolphin deberían servir, pero
  no están probados. Un adaptador con el driver WinUSB deja de servirle a Windows como Bluetooth
  normal.
- Una barra sensora (cualquiera: son dos luces infrarrojas).
- Los juegos de pistola con `Input API = RawInput` en TeknoParrot.
- .NET 8 o posterior, solo para la herramienta de prueba y calibración `TPWiimote.exe`.
- Dolphin y Cemu cerrados mientras juegas: el adaptador solo lo puede usar un programa a la vez.

## Instalación

1. Descarga el zip de [Releases](../../releases) y descomprímelo de modo que quede
   `TeknoParrot\Wiimote\TeknoParrotWiimote.exe`.
2. Abre `Wiimote\TPWiimote.exe`. Dice si ha encontrado el adaptador. Pulsa un botón de un mando ya
   emparejado, o pulsa `S` y después el botón rojo SYNC de un mando nuevo.
3. Pulsa `C` para calibrar: apunta a cada esquina de la pantalla cuando te la pida y aprieta B.
4. Ciérralo (`Q`) y abre TeknoParrot con `Wiimote\TeknoParrotWiimote.exe` en vez de
   `TeknoParrotUi.exe`. Lanza un juego y pulsa un botón del mando.

Con LaunchBox u otro lanzador: haz que abra `Wiimote\TeknoParrotWiimote.exe` con los mismos
parámetros (`--profile=...`); se los pasa tal cual.

El manual completo está en [LEEME.txt](LEEME.txt).

## Juegos probados

Probados por el autor con mandos reales: The House of the Dead 4, House of the Dead Scarlet Dawn,
Dark Escape 4D, Deadstorm Pirates, Sailor Zombie, Luigi's Mansion Arcade, Time Crisis 3, 4 y 5,
Razing Storm, Too Spicy, Terminator Salvation, Jurassic Park, Haunted Museum I y II, Castlevania:
The Arcade, Lethal Enforcers 3 y Point Blank X. También viene una asignación para Silent Hill: The
Arcade. Los demás juegos de pistola con RawInput deberían funcionar con las reglas generales; el
registro lista los nombres de los botones del juego para poder asignarlos.

Algunos necesitan un ajuste propio (dispensador de tiques de Point Blank X, calibración de la
pistola en el menú de servicio de Time Crisis 3...): está en [LEEME.txt](LEEME.txt).

Time Crisis 4 (y los demás juegos de pistola del emulador PCSX2x6 de TeknoParrot): si no sale la
mira ni responde la puntería, añade `jvsmode=lightgun` a la sección `[data]` del fichero `.acgame`
del juego. Sin esa línea el emulador puede no tratarlo como juego de pistola.

## Limitaciones

- En los juegos sin señal conocida la vibración sigue al gatillo, no al juego: TeknoParrot no expone
  el retroceso de la pistola de la máquina. Las señales conocidas valen para versiones concretas de
  cada juego.
- Depende de piezas internas de TeknoParrot. Si una actualización las cambia, el añadido se
  desactiva solo y lo dice en `Wiimote\TPWiimote.log`; TeknoParrot sigue funcionando con normalidad.

## Compilar

Hace falta el SDK de .NET 8 en Windows. `compilar.cmd` deja el resultado en `dist\`. Pruebas:
`sh probar.sh 1` desde Git Bash. El diseño, las piezas de TeknoParrot de las que depende y cómo
adaptarlo a una versión nueva están en [DESARROLLO.md](DESARROLLO.md).

## Créditos y licencia

Creado por **LuismaSP89**, desarrollado con ayuda de IA (Claude).

La parte Bluetooth es un port a C# del passthrough Bluetooth de mandos de Wii del fork
[LuismaSP89/Cemu](https://github.com/LuismaSP89/Cemu), que deriva de CemuX y de
[Cemu](https://github.com/cemu-project/Cemu). Gracias a los proyectos Dolphin y Cemu.

Las posiciones de memoria de las señales de vibración de los juegos las averiguó argonlefou para
[DemulShooter](https://github.com/argonlefou/DemulShooter) y
[U-Shoot](https://github.com/argonlefou/U-Shoot); aquí no se usa código de esos proyectos. Localizar
la memoria de PCSX2x6 por su variable exportada `EEmem` es idea de m33ts4k0z, tomada de U-Shoot.

Licencia [Mozilla Public License 2.0](LICENSE).

Este proyecto no está afiliado a TeknoParrot ni a Nintendo, ni cuenta con su respaldo. No contiene
código de TeknoParrot ni ficheros de juegos. Wii es una marca de Nintendo.
