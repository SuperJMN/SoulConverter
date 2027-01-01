# SoulConverter

Biblioteca .NET y herramienta de línea de comandos para convertir música y
efectos de sonido entre cinco sistemas. Admite VGM y VGZ para las consolas
de 8 bits y Mega Drive, y SPC para Super NES, en ambos sentidos.

| Chip | Consola | En la línea de comandos |
|---|---|---|
| **2A03** | NES / Famicom | `nes` |
| **DMG** | Game Boy | `gb` |
| **SN76489** | Master System, Game Gear | `sms` o `gg` |
| **YM2612 + SN76489** | Sega Mega Drive / Genesis | `md` (`genesis`, `ym2612`) |
| **SPC700 + S-DSP** | Super NES | `snes` o `spc` |

Cada lector reproduce el origen en memoria y crea una línea temporal con las
notas, el volumen, el timbre, las muestras y el panorama de cada voz. Cada
escritor adapta esa información al chip de destino y reduce la polifonía
cuando faltan canales. Los cinco lectores y escritores cubren las veinte
direcciones de conversión.

## Super NES como destino

```bash
soulconverter convert tema.nes.vgz --to snes -o tema.spc
soulconverter convert efecto.gb.vgm --to spc --report out --wav --spectrogram
```

```csharp
var resultado = VgmConverter.Convert(datos, SoundChip.SnesDsp);
File.WriteAllBytes("tema.spc", resultado.OutputBytes);
```

El archivo SPC v0.30 es autónomo. Incluye la CPU y el DSP inicializados,
los metadatos ID666 y la duración y el bucle en xid6. El programa SPC700
usa el temporizador 0 para reproducir los cambios de registro con una
resolución de 0,5 ms. Si el original tiene introducción, al repetir vuelve
al primer instante del bucle. Los efectos sin bucle terminan en silencio.

El banco BRR contiene pulsos, el triángulo de 32 pasos y las formas de onda
programadas en la RAM del Game Boy. Las voces FM se aproximan con pulsos
según su brillo. El ruido usa el generador del S-DSP. Si hay DPCM o DAC,
se reserva una voz para reproducir esas muestras en BRR. El resto de las
ocho voces queda disponible para tonos. Las notas demasiado agudas se
limitan al rango del S-DSP.

El programa, el directorio, las muestras y la secuencia comparten 64 KiB.
Si falta espacio, el conversor puede reducir la frecuencia de muestreo,
omitir muestras o acortar la secuencia. El aviso `spc-capacity` indica
qué ha ocurrido. Consulta `output.brr_bytes`, `output.brr_samples`,
`output.sequence_bytes` y `output.duration_seconds` en el informe. Un
archivo recortado termina en silencio. El límite de reproducción es de
600 segundos o 120 000 ticks, lo que se alcance antes.

## Super NES como origen

Cada archivo `.spc` contiene el programa del SPC700 y las muestras BRR de
los instrumentos. SoulConverter ejecuta ese programa en memoria y sigue
las ocho voces del S-DSP. A partir de la periodicidad de cada muestra y la
velocidad de reproducción estima la altura de las notas. No necesita una
ROM, un emulador instalado ni archivos de instrumentos externos.

```bash
soulconverter convert tema.spc --to nes -o tema.nes.vgz
soulconverter convert tema.spc --to gb -o tema.gb.vgz
soulconverter convert tema.spc --to sms -o tema.sms.vgz
soulconverter convert tema.spc --to gg -o tema.gg.vgz
soulconverter convert tema.spc --to md -o tema.md.vgz
```

La API acepta los mismos bytes en `VgmConverter.Convert`. Detecta
`SoundChip.SnesDsp` por la cabecera. Game Gear
y Master System comparten `SoundChip.Sn76489` y el sufijo automático `.sms.vgm`.
NES, GB y los dos PSG reducen la polifonía a tres tonos y ruido. Mega Drive
mezcla los golpes BRR superpuestos a 16 kHz en el DAC del YM2612 y conserva
cinco voces FM para melodía, bajo y acompañamiento. El banco PCM viaja en
el propio VGM y el informe incluye el número de golpes en `dac.hits`.
Si no detecta percusión muestreada, quedan disponibles las seis voces FM.
Para reproductores sin DAC, `ConversionOptions.SpcUseDac = false` permite
sintetizar caja, bombo y platos en FM. El PSG queda libre para efectos.

En Game Boy, Master System y Game Gear, si coinciden dos o más tonos del
SPC, el conversor mide el pico de los canales que conserva, incluido el
ruido. Aprovecha el margen disponible con una sola ganancia para toda la
pieza, hasta 8 dB. En el PSG se aplica en pasos de 2 dB. Si coinciden tres
tonos y ruido, la ganancia se limita también por la suma de sus amplitudes
para dejar margen en la mezcla. En Game Boy se aplica antes de ajustar
las envolventes. El informe indica la ganancia aplicada
en `output.spc_gain_db` cuando es positiva. El nivel de salida también
depende del mezclador del reproductor o emulador.

Cuando faltan canales, el conversor reserva el primer pulso para la melodía
estimada y el tercero para el bajo. Da preferencia a las voces sostenidas
frente a los ecos y atenúa el acompañamiento. En NES puede empaquetar hasta
6 KiB de percusión BRR como DPCM en el propio VGM. Los golpes comparten un
único canal y se reutiliza la afinación más frecuente de cada muestra.
La ROM de RetroSharp incorpora esos datos durante la compilación.

La duración se toma de xid6 o de ID666 (texto o binario), incluyendo el
fundido final. Si hay un bucle en xid6 se conserva una pasada completa.
Cuando faltan las etiquetas de tiempo se usan 180 segundos. Sin bucle,
final explícito en xid6 ni fundido, se buscan tres repeticiones idénticas al final, de
al menos medio segundo y con ataques. Esta heurística puede confundir un
compás repetido con un bucle. Para fijar una duración y omitir los bucles
y fundidos automáticos, usa `--duration 12.5` o
`new ConversionOptions { DurationSeconds = 12.5 }` al leer el SPC.

Con `Analyze = true`, `--report`, `--wav` o `--spectrogram`, la referencia
SPC se obtiene ejecutando el propio archivo. Mezcla las ocho voces BRR
a 32 kHz con envolventes, ruido, modulación de tono y eco con filtro FIR,
y entrega audio mono a 44,1 kHz. Las métricas por canal comparan tres
partes tonales y ruido. La interpolación lineal, las envolventes y el eco
son aproximaciones. Los SPC que dependen de nuevas cargas desde la consola
pueden quedar incompletos.

## La biblioteca

```bash
dotnet add package SoulConverter
```

```csharp
using SoulConverter;

byte[] nes = File.ReadAllBytes("tema.nes.vgz");            // VGM o VGZ; el chip se lee de la cabecera

ConversionResult result = VgmConverter.Convert(nes, SoundChip.Sn76489);

File.WriteAllBytes("tema.sms.vgm", result.Vgm);           // VGM sin comprimir para este destino
foreach (var warning in result.Warnings)                   // lo que el destino no toca igual
    Console.WriteLine($"{warning.Code}: {warning.Message}");

if (result.IsSilent)                                       // p. ej. un efecto hecho solo de DPCM
    Console.WriteLine("este log no suena en el destino: prueba con otro log del mismo recurso");
```

Todo ocurre en memoria: bytes (o un `Stream`) de entrada, bytes y avisos de
salida. La biblioteca no imprime nada ni toca ficheros, y no tiene dependencias.
Está compilada para .NET 10.

| Miembro | Qué hace |
|---|---|
| `VgmConverter.Convert(bytes, chip, opciones)` | convierte. Un log que ya es del chip de destino se devuelve tal cual. |
| `VgmConverter.DetectChip(bytes)` | dice de qué chip es un log. |
| `VgmConverter.AnalyzeDpcm(bytes)` | las muestras DPCM de un log de NES, decodificadas y clasificadas. |
| `ConversionResult.OutputBytes` (alias de `.Vgm`), `.Warnings`, `.IsSilent` | el archivo de destino (SPC o VGM), lo que se pierde (con un `Code` estable, ver `WarningCodes`) y si el resultado no suena nunca. |
| `ConversionResult.Report`, `.Summary` | el informe completo como JSON y su versión en texto. |
| `ConversionOptions` | `TickHz`, `VolumeMode`, `TransposeOutOfRange`, `Dpcm`, `DpcmRoles`, `MegaDriveDrums`, `SpcUseDac`, `DurationSeconds`, `Analyze`, `SourceName`. |
| `DemoSongs` | tres logs de NES sintéticos para probar. |
| `WavFile`, `SpectrogramImage` | escriben los renders de `Analyze` como WAV y como PNG comparativo. |

Los errores de formato son `VgmFormatException`; un chip sin soporte (o un chip de expansión de la NES) es `UnsupportedChipException`, con el
nombre del chip en el mensaje.

Como la entrada puede venir de cualquier sitio, hay límites: un log de más de
64 MB (comprimido o descomprimido) o de más de una hora también es
`VgmFormatException`, y `TickHz` va de 1 a 1000. En VGM, la duración y el bucle salen de
los comandos del log, no de los totales de la cabecera, que pueden mentir.

## La línea de comandos

La orden es una capa fina sobre la biblioteca: lee y escribe ficheros e imprime
lo que la biblioteca informa.

```bash
dotnet tool install -g SoulConverter.Tool

# Un fichero: NES -> Game Boy (el destino por defecto de un log de NES)
soulconverter convert tema.nes.vgz -o tema.gb.vgm

# Game Boy -> NES (el destino por defecto de un log de Game Boy)
soulconverter convert tema.gb.vgz -o tema.nes.vgz

# Cualquier otra dirección, diciendo el destino
soulconverter convert tema.nes.vgz --to sms
soulconverter convert tema.sms.vgm --to gb
soulconverter convert tema.nes.vgz --to md
soulconverter convert tema.sms.vgm --to md --md-drums kit
soulconverter convert tema.md.vgz --to nes

# Con informe JSON, WAVs de referencia y espectrograma comparativo
soulconverter convert tema.nes.vgz -o out/tema.gb.vgm --report out --wav --spectrogram

# Un directorio entero
soulconverter convert temas/ -o convertidos/

# Reconstruye la batería de DPCM sobre los canales del Game Boy
soulconverter convert tema.nes.vgz -o tema.gb.vgm --dpcm balanced

# Una versión por estrategia, para elegir de oído
soulconverter convert tema.nes.vgz -o tema.gb.vgm --variants

# Genera un VGM de NES sintético para probar sin material con copyright
soulconverter demo -o demo.vgm
```

Desde el repositorio, sin instalar nada: `dotnet run --project src/SoulConverter.Cli -- convert …`.

### Opciones

| Opción | Efecto |
|---|---|
| `--to auto\|nes\|gb\|sms\|gg\|md\|snes\|spc` | chip de destino (`md` admite los alias `genesis` y `ym2612`). `auto` (por defecto) lleva un log de NES al Game Boy y uno de Game Boy a la NES; los archivos de SN76489, Mega Drive y Super NES necesitan que indiques destino. |
| `--duration N` | duración explícita de una entrada SPC en segundos, mayor que cero y hasta 600. |
| `--tick-hz N` | resolución de la rejilla de conversión (sigue la tasa de la cabecera VGM —50 Hz en PAL, 60 Hz en NTSC— por defecto, de 1 a 1000). Súbelo si el tema usa arpegios rápidos. |
| `--volume-mode envelope` | (por defecto, destino Game Boy) ajusta la unidad de envolvente por hardware del Game Boy (64 Hz) a la curva de volumen de cada nota —incluidos los *fades* por software de NES, SN76489 y Mega Drive— con un único disparo por nota (re-anclando sólo si la curva diverge mucho). Suena limpio, sin zumbido a 60 Hz, y ocupa menos. |
| `--volume-mode retrigger` | volumen fijo por tick igual al del origen, re-disparando el canal cada vez que cambia. Sigue la dinámica tick a tick, a costa de más bytes y cortes de fase en notas con *fade*. |
| `--no-transpose` | recorta las notas por debajo del rango del destino en vez de subirlas una octava. |
| `--report DIR` | escribe un JSON por fichero con todas las métricas. |
| `--wav` | escribe el render del origen y el del destino para comparar de oído. |
| `--spectrogram` | escribe un PNG con los dos espectrogramas apilados. |
| `--dpcm off\|safe\|balanced\|full` | qué hacen el Game Boy (`gb`) y el SN76489 (`sms`) con las muestras de origen (DPCM de NES o DAC de Mega Drive). Por defecto `off`. |
| `--variants` | genera un fichero por estrategia (`tema.off.gb.vgm`, `tema.safe.sms.vgm`, …) y una tabla comparativa para destinos `gb` y `sms`. Respeta la extensión que pidas: con `-o tema.vgz` salen cuatro `.vgz`. |
| `--dpcm-role ADDR=ROL` | corrige a mano la clasificación de una muestra, p. ej. `--dpcm-role 0xEA80=kick`. Repetible. |
| `--dpcm-dump DIR` | escribe un WAV por muestra decodificada para comprobar la clasificación de oído (en logs de NES y Mega Drive). |
| `--md-drums faithful\|kit` | en destino Mega Drive (`md`), elige entre traducción fiel 1:1 (`faithful`, por defecto) o mejorar la percusión de ruido 8-bit y DPCM a una batería sintetizada de Mega Drive (`kit`: bombo y caja PCM en CH6 DAC, charles/plato y timbales FM en CH4/CH5, manteniendo intactos el ruido sostenido y los bajos DPCM tonales). |
| `--quiet` | solo imprime errores. |
| `demo --song four-channel\|drum-kit\|sampled-bass` | cuál de los tres temas sintéticos escribir. |

Super NES genera un archivo `.spc`. En los demás destinos, `.vgm` sale en claro y `.vgz` sale
**gzipeado de verdad**, que es lo único que distingue a los dos formatos.

Código de salida: `0` correcto (aunque haya avisos), `2` si algún fichero de un
lote falló, `1` si falló todo.

## Qué voz va a qué canal

Las voces se emparejan por posición en los tres chips:

| Estado musical | NES 2A03 | Game Boy DMG | SN76489 | Mega Drive (YM2612 + SN76489) |
|---|---|---|---|---|
| tono 1 | Pulse 1 (`$4000-$4003`) | CH1 square (`$FF10-$FF14`) | tono 0 | FM 1 (parche adaptado al timbre) |
| tono 2 | Pulse 2 (`$4004-$4007`) | CH2 square (`$FF16-$FF19`) | tono 1 | FM 2 (parche adaptado al timbre) |
| tono 3 | Triangle (`$4008-$400B`) | CH3 wave (`$FF1A-$FF1E` + wave RAM) | tono 2 | FM 3 (triángulo/onda cálida) |
| tonos extra | reducidos a 3 voces | reducidos a 3 voces | reducidos a 3 voces | FM 4-6 + PSG 0-2 |
| ruido | Noise (`$400C-$400F`) | CH4 noise (`$FF20-$FF23`) | ruido | SN76489 integrado (ruido) |
| muestras | DMC / DPCM (`$4010-$4013`, transcodifica DAC de Mega Drive) | no hay: se re-sintetizan con `--dpcm` (ver abajo) | no hay: se re-sintetizan con `--dpcm` (ver abajo) | FM 6 en modo DAC (`0x2B` + banco `0x67`) |

El sweep, las envolventes, el length counter y el linear counter del origen se
resuelven al reproducirlo; al destino le llega ya el resultado, como cambios de
periodo y de volumen.

### Hacia el Game Boy

Los duty de los pulsos pasan 1:1 (12.5/25/50/75 %). El tono 3 va al canal wave,
con un triángulo de 32 pasos en wave RAM si viene de la NES y una cuadrada si
viene del SN76489. El ruido toma el vecino más cercano sobre la rejilla
`(shift, divisor)`. El sweep del hardware del Game Boy se deja desactivado
(`NR10 = 0x00`) salvo cuando lo pide una receta de percusión, y se limpia siempre
al devolver el canal. Por defecto (`--volume-mode envelope`), CH1, CH2 y CH4
ajustan una envolvente hardware de 64 Hz (`NR12`/`NR22`/`NR42`) a la trayectoria
de volumen de cada nota —aunque el origen haga el *fade* por software—, evitando
los re-disparos a 60 Hz y re-anclando sólo ante re-ataques o divergencias
fuertes.

### Hacia la NES

Los logs de Game Boy conservan su temporización absoluta: cada cambio se escribe
en la muestra en que ocurrió, no en una rejilla. Los volúmenes se escriben como
volumen constante, así que una envolvente del origen llega como los cambios de
volumen que produjo. Desde Game Boy el canal wave va al triángulo; desde el
SN76489 los tres tonos son idénticos, así que si solo suenan uno o dos van todos
a los pulsos y, si suenan los tres, al triángulo va la voz más grave, fuerte y
estable mientras los pulsos y el ruido se escalan para igualar el nivel fijo del
triángulo sin apenas recortar su envolvente. Desde Mega Drive el escalado de
ganancia frente al triángulo fijo también compensa la diferencia de nivel entre
el bajo y los pulsos/ruido. Los pulsos se escriben con el sweep en modo resta
(`$4001 = $08`), porque en modo suma la unidad de sweep silencia todo pulso por
debajo de 109 Hz; y un triángulo que vuelve de un silencio recarga `$400B`,
porque sus contadores se agotaron mientras callaba.

Cuando el origen trae muestras PCM (como la batería DAC del canal 6 del YM2612
en Mega Drive), el escritor las **transcodifica de forma nativa a DPCM de 1 bit**
del 2A03: filtra primero silencios y rampas (`artifact`), elige la frecuencia
más cercana de la tabla DMC, remuestrea y codifica en modulación delta centrada
en `$4011 = 64`, deduplica muestras idénticas y las empaqueta alineadas a 64
bytes en `$C000-$FFFF` mediante bloques `0x67` tipo `0xC2`, disparándolas con
`$4010-$4013` y el bit 4 de `$4015`. Si alguna muestra excede la ventana de
16 KB del DMC se omite con un aviso en lugar de fallar.

### Hacia el SN76489

Una frecuencia pasa al periodo `3579545 / (32 * f)`; las notas por debajo de los
109.3 Hz suben octavas enteras. Un volumen lineal `v` (0-15) pasa a la atenuación
`round(20 * log10(15 / v) / 2)` en pasos de 2 dB. El triángulo suena a volumen 12
y el canal wave a su nivel de salida. El ruido toma la más cercana de las tres
frecuencias fijas del PSG; el modo corto de la NES y el LFSR de 7 bits del Game
Boy pasan a ruido periódico. **Solo se escriben los canales que suenan alguna
vez**, de modo que un efecto de sonido convertido ocupa esos canales y no los que
su log solo prepara o silencia. Con `--dpcm safe|balanced|full` también
re-sintetiza la percusión (y muestras melódicas en `balanced`/`full`) de origen
NES DPCM o Mega Drive DAC sobre el canal de ruido y, si la estrategia lo permite,
tomando prestado un canal tonal libre (con barrido descendente de cuadrada para
bombos) y restaurando siempre su periodo y atenuación al devolverlo.

### Hacia la Mega Drive

Emite un VGM sin comprimir que declara el **YM2612** (`7670454 Hz`) y el
**SN76489** (`3579545 Hz`). Cada voz tonal va a un canal FM con un parche de
dos operadores en algoritmo 2 adaptado al timbre original (pulsos al 12.5 %,
25 % y 50 %, triángulo cálido y aproximación de tabla de ondas), conservando la
dinámica de volumen en pasos de 0,75 dB (`TL`), el paneo estéreo (`L`/`R`) y el
punto de bucle (`0x1C`). El ruido se dirige al SN76489 integrado (usando el tono
2 silenciado como reloj si la frecuencia cae lejos de las tres tasas fijas). Las
muestras DPCM de la NES se transcodifican a un banco PCM (`0x67` tipo `0x00`) y
se reproducen de forma nativa en el canal 6 del YM2612 en modo DAC (`0x2B = 0x80`,
`0xE0` y `0x80-0x8F`) sin robar ningún canal melódico.

Con `--md-drums kit` (`ConversionOptions.MegaDriveDrums = MegaDriveDrums.Kit`),
la percusión de 8 bits se mejora a una batería completa de 16 bits generada por
procedimiento (sin muestras externas):

- **Ruido percusivo (NES, Game Boy, SN76489)**: segmenta el canal de ruido en
  golpes (por silencios, re-disparos, saltos bruscos de volumen o cambios de
  frecuencia) y clasifica bombos, cajas, charles cerrados y charles
  abiertos/platos según tasa de reloj, duración, forma de caída y modo corto.
  El ruido sostenido o plano (viento, motores, efectos continuos) permanece sin
  tocar en el SN76489 integrado.
- **DPCM de la NES**: reutiliza el clasificador de muestras (`Dpcm.AnalyzeAll`
  y `--dpcm-role`): bombos, cajas, charles y timbales se sustituyen por el kit
  de Mega Drive, los bajos muestreados (`tonal`) se conservan tal cual como PCM
  en el DAC y los artefactos de inicialización (`artifact`) se omiten.
- **Reparto de canales sin robos**: bombos y cajas (en tres niveles de
  intensidad) suenan como muestras PCM de 8 bits a 11025 Hz en el canal 6 DAC;
  los charles metálicos (FM con multiplicadores inarmónicos y *feedback* máximo)
  van al canal FM 4 libre y los timbales FM afinados al canal FM 5 libre, de
  modo que las voces melódicas (FM 1-3) nunca se roban y los charles jamás
  cortan bombos ni cajas. El informe añade la sección `md_drums` con el desglose
  por rol.

### Desde la Mega Drive (reducción de polifonía)

El lector reproduce los 6 canales FM (incluyendo el modo especial del canal 3),
los 8 algoritmos, las envolventes ADSR por operador, el brillo de los moduladores
(que orienta la elección de ciclo de trabajo en destinos de pulso), el modo DAC
del canal 6 (tanto `0x67`/`0xE0`/`0x80-0x8F` y los comandos de stream DAC
`0x90-0x95` como escrituras directas `0x52 0x2A`, que se deduplican, se
transcodifican a DPCM en la NES y entran en el clasificador de percusión para
Game Boy y SN76489; los bloques PCM comprimidos `0x67` de tipo `0x40-0x7F` se
omiten) y las escrituras
del SN76489 compañero. Cuando el tema supera las 3 voces tonales de un destino de
8 bits, el reductor de polifonía colapsa primero las pistas de *chorus* desafinado
y los ecos con retardo, asigna roles (bajo al triángulo/onda, melodía al pulso 1
y armonía al pulso 2) y prioriza los ataques activos sobre las colas de *release*.

## La quinta voz: el DPCM en los otros canales

El NES tenía cinco canales y el Game Boy tiene cuatro. El que sobra es justo el
que no se puede traducir: el DMC reproduce muestras y el DMG no sabe hacerlo.
Como en la práctica ese canal casi siempre lleva **la batería**, tirarlo deja el
tema sin pegada.

La alternativa es no traducir el canal sino **lo que suena en él**: decodificar
cada muestra, medir qué es, y volver a tocarla con los generadores que sí tiene
el Game Boy. Un bombo es un cuadrado grave con barrido descendente; una caja es
ruido de banda media con caída rápida; un charles es ruido brillante de dos
frames. Ninguno de los tres necesita muestras.

Eso obliga a quitarle el canal a alguien durante unos frames, así que la
herramienta pone precio a ese robo y sólo paga cuando compensa.

```bash
soulconverter convert tema.nes.vgz -o tema.gb.vgm --variants
```

| Estrategia | Qué hace |
|---|---|
| `off` | descarta el DPCM (por defecto). El informe sigue diciendo qué se pierde. |
| `safe` | percusión sólo sobre el canal de ruido. La melodía no se toca jamás. |
| `balanced` | percusión sobre el ruido, y batería o bajo muestreado en un canal tonal cuando está lo bastante libre. |
| `full` | además refuerza los golpes en un segundo canal y presta canales con más soltura. |

### Cómo decide qué es cada muestra

Cada muestra distinta se decodifica y se mide: duración efectiva, posición del
ataque, caída, reparto de energía en tres bandas, centroide, planitud espectral,
tono y su confianza, y deriva de tono. Un conjunto de reglas con nombre puntúa
cada rol, y los pesos negativos son vetos. El informe dice siempre **por qué**:

```
0xE980  257B x33 -> snare    (0.769)  ruido a 4681 Hz para un centroide de 1128 Hz durante 39 ms
   why: mid-band dominant, crack centroid, crack length, little bass, dies away
0xEA80  897B x26 -> kick     (0.625)  cuadrado con barrido desde 403 Hz durante 66 ms
   why: low-band dominant, bass pitch, short body, downward sweep, not bright
0xE000  129B x 1 -> artifact (1.000)  descartada
   why: peak at the tail, below the DMG's range
```

Si se equivoca, se corrige a mano con `--dpcm-role 0xE000=kick` (o
`ConversionOptions.DpcmRoles` desde la biblioteca), y el informe marca la muestra
como corregida. Con `--dpcm-dump DIR` (`VgmConverter.AnalyzeDpcm`) obtienes un WAV
por muestra para juzgar tú.

### Cuando el DPCM no es la batería sino el bajo

Hay una segunda escuela de driver, la de *Journey to Silius* o *Gremlins 2*, que
usa el canal de muestras como **instrumento melódico**: una sola grabación de
bajo, retocada de tono cambiando la frecuencia de reproducción. Suena grave,
oscuro y percusivo, exactamente igual que un bombo, y por eso mirando la forma de
onda de un golpe suelto **no se pueden distinguir**.

La pista no está en el sonido, está en el arreglo: *nadie transpone un bombo*.
El DMC sólo tiene un mando de tono —el divisor de reloj—, así que **cuántas
afinaciones distintas usa el driver mide cuánto le importa el tono al
compositor**. Eso da una gradación:

| Afinaciones de una misma muestra | Qué es | Cómo se toca |
|---|---|---|
| una | un tambor fijo | bombo, caja o charles |
| dos, separadas ≥2 semitonos | un tambor **afinado** | la afinación principal sigue siendo el pulso; las desviaciones son timbales |
| tres o más | un **instrumento** | notas reales al tono que les toca |

Esa comprobación necesita ver el tema entero, no la muestra, así que vive en el
análisis global y no en las reglas.

El escalón del medio importa más de lo que parece. El *Overworld* de Super Mario
Bros. 3 toca su muestra de bombo una cuarta más grave durante tres golpes: es un
redoble de timbal, y el oyente lo echa de menos si no está. Aisladas, las dos
variantes son la misma grabación, miden idéntico y puntúan idéntico (bombo 6.5,
timbal 4.5 las dos), así que ninguna regla sobre la forma de onda puede
separarlas. Sólo el arreglo lo dice.

Y hay que tocarlo como lo que es: un bombo de chiptune **barre** el tono hacia
abajo, que es justo lo que lo hace sonar a bombo — y justo lo que borra la
afinación de un timbal. Un timbal mantiene su tono y **resuena**: la muestra de
Mario 3 sigue al 16 % de su pico después de un cuarto de segundo, y recortada a
su transitorio es un clic. Se reconstruye en el canal wave, con el timbre sacado
de la propia grabación y el volumen bajando a mano por la cola, porque ese canal
no tiene envolvente por hardware.

En cuanto una muestra pasa la prueba melódica deja de ser percusión y se toca
como una nota real. En el tema medido (275 disparos, 80 % del tema con el DMC
sonando) eso sube la correlación en la banda de 40-100 Hz de 0.28 a 0.65.

Un efecto lateral: las notas más graves de un instrumento transpuesto caen por
debajo del suelo de detección de tono. Se recupera heredando el tono de una
hermana y escalándolo por la razón de velocidades, que es exacta porque el DMC es
un divisor.

La delta-modulación tiende dos trampas que costaron sangre y que conviene conocer
si se toca el clasificador:

- **Periodicidad artificial.** El filtrado del DPCM hace que hasta una caja dé
  confianza de tono de 0.87. Por eso un sonido que se apaga en menos de una
  décima de segundo se veta como tonal por muy periódico que parezca.
- **Dither obligatorio.** El formato no puede quedarse quieto: siguiendo algo más
  lento que dos escalones por muestra alterna arriba y abajo. La dirección
  muestra a muestra no dice nada, y el silencio codificado es un zumbido de
  16 kHz que parece un charles. Ambos se resuelven midiendo sobre la tendencia
  suavizada y descartando lo que no supera el escalón del DAC.

### Qué se cobra por robar un canal

El coste es perceptual, no aritmético. Silenciar una nota de bajo sostenida es
caro; silenciar un charles de un frame no lo es, porque el golpe que lo sustituye
lo enmascara de todos modos. Esa segunda medición es la que hace que quepa la
batería: en material real el canal de ruido del NES está ocupado un 5 % del tema,
y lo poco que toca cae exactamente sobre los golpes.

Se compara **coste por frame contra beneficio por frame**, y ese detalle importa
más de lo que parece: comparar el coste acumulado de N frames contra el beneficio
de un golpe hace que el veredicto dependa de cuánto dure la nota, así que ninguna
nota larga podría entrar jamás. El error pasa desapercibido mientras todo lo que
se coloca son golpes cortos y parecidos, y sale a la luz en cuanto aparece un
bajo sostenido.

Entre los canales que salen a cuenta se elige **el más barato**, no el primero
que se pueda pagar, con un margen de tolerancia para que la preferencia de timbre
siga mandando en los empates. Sin ese margen la herramienta arrasaba el triángulo
teniendo un pulse libre al lado.

Para saber si una ráfaga de ruido es decoración o una voz, la pregunta no es
cuánto dura sino **si decae desde su pico o se sostiene**: el NES lo escribe
explícitamente en el bit de envolvente. Una nota que se mantiene es una parte
musical y se respeta aunque sea corta.

Dos invariantes se cumplen siempre:

- **Todo canal prestado se devuelve.** Nunca se queda mudo ni con los ajustes del
  tambor. `NR10` se limpia (si no, desafina la siguiente nota) y la wave RAM del
  triángulo se recarga.
- **El DMC era monofónico**, así que cada voz se trunca en el siguiente disparo.
  Y ninguna nota puede durar más que su propia muestra, salvo que el original la
  hiciera bucle.

### Un canal libre no es un registro libre

Que un canal esté callado no significa que quepa cualquier cosa en él. El
enmascaramiento y la disonancia ocurren **entre frecuencias, no entre canales**:
un bombo reconstruido como cuadrada barrida de 403 a 183 Hz es, se llame como se
llame, una nota grave. Puesto en un pulse libre mientras el triángulo camina el
bajo a 196 Hz, no se oye como un tambor que encontró sitio; se oye como el bajo
tocando una nota falsa, porque eso es lo que hace el oído con dos tonos cuadrados
a un semitono.

Así que además del coste de expropiación se cobra un **coste de registro**: un
candidato con tono paga por acercarse a menos de una octava de otra voz que esté
sonando, y paga el peor instante, no la media —un batido se oye en cuanto ocurre,
diluirlo entre los frames limpios lo abarataría—. La ventana se extiende cuatro
frames a cada lado del golpe, porque el oído agrupa por cercanía en el tiempo y
un golpe grave metido en el hueco entre dos notas del bajo sigue leyéndose como
parte del bajo. Se excluye la voz del propio canal anfitrión: a esa se la
sustituye, no se compite con ella.

El ruido no tiene tono y por eso no puede desafinar con nadie: eso es lo que lo
convierte en el sitio natural de un golpe grave cuando el registro está ocupado.
El refuerzo en un segundo canal, que es un lujo, se descarta ante cualquier
choque por pequeño que sea.

Es el mismo error de siempre en otra magnitud: el modelo medía ocupación de canal
cuando el fenómeno es de banda.

### El bajo descansa sin chasquear

El triángulo del NES calla entre casi todas las notas y cambia de nota sin
articular: su secuenciador **no se reinicia nunca**, y eso es justo lo que hace
que la línea de bajo suene continua. Traducir eso al Game Boy tiene dos trampas,
y la conversión caía en las dos.

La primera: `$400B` marca el triángulo como "re-disparado", pero lo que recarga
es el contador lineal, **no la fase**. Traducirlo a un disparo de `NR34` sí
reinicia la wave RAM del Game Boy, que vuelve a su primera muestra —el pico del
triángulo—, así que la salida salta ahí desde donde estuviera: un clic en cada
nota. Ahora CH3 se arranca una vez y no se vuelve a disparar; los cambios de nota
escriben el periodo y nada más.

La segunda: para callar se apagaba el DAC (`NR30`), que es el *pop* clásico del
canal wave del DMG. Ahora se baja el nivel de salida a cero (`NR32`), que silencia
sin mover el DAC — y como nada deshabilita el canal, volver de un silencio
tampoco necesita disparo. En un tema de medio minuto: **de 51 disparos y 27
apagados de DAC a 1 y 1**.

Medido sobre el bajo aislado, contra el triángulo del NES aislado:

```
   banda        antes    ahora
  250-500 Hz    1.13     0.99
 500-1000 Hz    1.21     1.03
   1-2 kHz      1.52     1.14   <- los clics vivían aquí
   2-5 kHz      1.37     1.12
```

El fundamental nunca estuvo mal (1.00 y 1.02): lo que sobraba era el ataque que
el original no tenía. El sintetizador de referencia reiniciaba la fase igual que
el hardware, pero trataba las dos formas de callar como equivalentes, así que
ninguna métrica global lo veía: sólo aparece al aislar el canal y compararlo con
su original.

### Resultado sobre material real

El BGM del runner de RetroSharp: 60 disparos, 4 muestras distintas.

```
   preset    bytes      hits   attacks  envelope  spectral
      off    13109      0/60     0.763     0.555     0.982
     safe    13637     59/60     0.830     0.693     0.986
 balanced    13895     59/60     0.822     0.709     0.986
     full    14054     59/60     0.830     0.721     0.986
```

El golpe que falta es el blip de nivelación del DAC del driver: se descarta a
propósito. Ninguna de las tres estrategias activas roba un solo frame de
melodía en este tema. **La tabla ordena por parecido a otro chip, no por lo bien
que suena: elige de oído.**

Las cifras globales no lo enseñan, pero el redoble de timbal del compás 15 sí:
en su banda (110-170 Hz) `balanced` pasó de 703 a 1855 al reconocerlo, contra
1889 del original. Tres golpes de sesenta no mueven una media, y aun así son lo
primero que se echa en falta. Por eso las métricas aquí son informe y no examen.

El bombo de este tema es tonal, así que hasta que se cobró el registro se metía
en la banda del bajo: **15 de sus 23 golpes acababan en un pulse como cuadrada
grave, y 9 sonaban encima del triángulo**, en un caso a 183 Hz contra 196 Hz, un
semitono. Cobrando la banda quedan 5 en el pulse y **ninguno solapa con el bajo**,
en ninguna de las tres estrategias. El exceso de energía media (250-600 Hz), que
es donde se oía la cuadrada haciendo de bajo, baja de 1.42 a 1.34 en `balanced` y
de 1.57 a 1.39 en `full`.

El otro caso, un tema comercial cuyo DPCM es la línea de bajo (275 disparos, el
DMC sonando el 80 % del tiempo, cuatro grabaciones tocadas a cinco velocidades):

```
   preset    bytes      hits   attacks  envelope  spectral
      off    52699     0/275     0.891     0.605     0.960
     safe    52648     2/275     0.887     0.604     0.960
 balanced    65131   231/275     0.875     0.689     0.968
     full    65914   274/275     0.868     0.719     0.968
```

Aquí `safe` casi no puede hacer nada, porque un bajo no cabe en el canal de
ruido: su promesa es no tocar la melodía, y cumplirla significa quedarse quieta.
Por bandas, contra la referencia con su DPCM sonando:

```
   banda        off     safe  balanced     full
 40-100 Hz    0.510    0.510     1.027    1.103    <- el bajo muestreado
100-170 Hz    0.910    0.910     1.221    1.216    <- el triángulo
170-400 Hz    1.175    1.175     1.350    1.377
  400-1 kHz   1.445    1.444     1.634    1.653
```

El bajo muestreado pasa de faltar la mitad a estar entero. Que el resto del
espectro se pase de largo es el precio de reconstruir con generadores lo que era
una grabación: una cuadrada tiene más armónicos que la muestra que sustituye.

## Qué se pierde, y por qué

Cada pérdida llega como un aviso en `ConversionResult.Warnings`, una vez.

- **DPCM / DAC.** Ni el Game Boy ni el SN76489 tienen canal de muestras. Con
  `--dpcm off` (por defecto) el tema se queda sin percusión de muestras; con
  `safe`, `balanced` o `full` se reconstruye en ambos destinos con los
  generadores del chip (ruido y, opcionalmente, canales tonales prestados), que
  recupera el ritmo y el ataque, no el timbre exacto de la grabación. Un efecto
  hecho solo de muestras deja el destino mudo con `--dpcm off`: `IsSilent` lo
  dice. En NES 2A03 el DAC de Mega Drive se transcodifica de forma nativa a DPCM
  de 1 bit dentro del límite de 16 KB del DMC.
- **Los graves.** El canal wave del Game Boy no baja de 32 Hz, sus cuadradas de
  64 Hz y los tonos del SN76489 de 109 Hz. Las notas por debajo se suben octavas
  enteras (y se avisa), o se recortan con `--no-transpose`.
- **Los timbres.** El SN76489 solo tiene cuadradas al 50 %: los demás duty, el
  triángulo y la tabla de ondas suenan como cuadradas. La tabla de ondas del Game
  Boy suena en la NES con el triángulo fijo del 2A03.
- **La dinámica del canal wave y del triángulo.** CH3 solo tiene cuatro niveles
  (0/25/50/100 %) y no tiene envolvente; el triángulo de la NES no tiene volumen.
- **El ruido no es equivalente.** Las 16 frecuencias de la NES no coinciden con
  la rejilla del Game Boy ni con las tres del SN76489. El informe da la desviación
  en cents; en los extremos pasa de 100 cents y se nota.
- **El estéreo.** El panning del Game Boy y el de la Game Gear suenan en mono; un
  canal que no va a ningún lado calla.
- **Los efectos más rápidos que la rejilla.** A 60 Hz un arpegio que el motor
  original actualiza varias veces por frame se pierde en parte. `--tick-hz 240`
  lo recupera a costa de tamaño.
- **Chips de expansión.** VRC6, VRC7, FDS, MMC5, Namco 163 y Sunsoft 5B se
  rechazan con un error que nombra el chip. Solo se acepta el 2A03 base.

## Las métricas son un informe, no un aprobado

Con `ConversionOptions.Analyze` (la línea de comandos lo activa sola cuando
imprime el resumen o escribe WAV, PNG o informe) se miden error de pitch en cents
por canal, correlación de envolvente, correlación espectral y relación de RMS,
comparando dos renders propios: el del log de origen y el del log convertido. El
del 2A03 incluye sus muestras DPCM; el del DMG reproduce **los bytes del VGM
emitido**, no el modelo intermedio.

Esos números están para decidir si el resultado te vale, no para bloquear nada. La
conversión nunca falla por una métrica. Dos chips distintos no pueden dar un render
igual, y perseguir la igualdad sería el objetivo equivocado: lo que importa es que
el tema se reconozca y suene bien.

Ejemplo real (el BGM del runner de RetroSharp, 28,6 s, con `--dpcm off`):

```
channel     active   notes  retrig  transp    cents  on/off
pulse1         891      79     667       0      0.8    1.00
pulse2         922      81     687       0      2.1    1.00
triangle       963      51      51       0      0.9    1.00
noise           81      76      76       0    111.9    1.00

envelope correlation : 0.555
spectral correlation : 0.982
```

La correlación de envolvente es baja **a propósito**: el render de referencia del
NES toca el DPCM, así que la diferencia mide exactamente el hueco que deja la
batería ausente. Reconstruirla lo sube a 0.72. Antes de que el render de
referencia fuese honesto, ese mismo número daba 0.974 y no significaba nada.

## Compatibilidad con RetroSharp

RetroSharp referencia este paquete para crear, mientras compila un juego, el log
que necesita el chip de una consola a partir del log que el juego tiene. Los
escritores se ciñen a lo que lee su `VgmImporter`, que es estricto:

- Solo emiten el comando de escritura del chip (`0xB4` para el 2A03, `0xB3` para
  el DMG, `0x50` para el SN76489), las esperas `0x61` y `0x62`, y `0x66`. La
  etiqueta GD3 va después del `0x66`, donde ningún consumidor la lee como comando.
- Declaran solo el reloj de su chip en la cabecera (`0x84`, `0x80` o `0x0C`).
- El escritor del DMG solo usa los registros `0x00-0x16` (`$FF10-$FF26`) y
  `0x20-0x2F` (wave RAM).
- Trasladan el punto de loop a `0x1C`/`0x20`.

`GameBoyTargetTests` y `SixDirectionsTests` fijan ese contrato para que no se
rompa por accidente.

## Tests

```bash
dotnet test
```

Los tests pasan por la API pública (`VgmConverter` y la orden `soulconverter`) y
comprueban resultados observables. La prueba de las seis direcciones escribe una
partitura hecha a mano como log de cada chip, la convierte y lee el log de
destino con un decodificador propio de los tests, independiente de los lectores
de la biblioteca: las notas dentro de 20 cents (módulo octavas), los comienzos y
finales dentro de un frame, y los volúmenes dentro de un paso de la escala del
destino.

No se versiona nada derivado de una ROM comercial: los logs de los tests son
partituras escritas en los propios tests o los temas sintéticos de `DemoSongs`.

## Publicar

Lo publica [DotnetDeployer.Fleet](https://github.com/SuperJMN/DotnetDeployer.Fleet) a
partir de `deployer.yaml`: compila `SoulConverter.sln`, pasa los tests y sube a NuGet
`SoulConverter` (la biblioteca) y `SoulConverter.Tool` (la herramienta dotnet, orden
`soulconverter`). La versión sale de GitVersion (`GitVersion.yml`).

## Trabajo futuro

- Soporte de chips de expansión (VRC6 es el más plausible: son dos pulses más).
- Formas de onda de wave RAM alternativas al triángulo, por tema.
- El 14 % de energía que aún sobra en 1-2 kHz del bajo aislado en el Game Boy,
  procedente de los silencios: bajar `NR32` a 0 salta de la onda al cero, mientras
  que el triángulo de la NES al callar se congela en su último valor. Un fade
  escalonado (100 → 50 → 25 → 0) lo suavizaría a costa de añadir cola a las notas.
- El escritor de la NES reescribe `$4003`/`$4007` en cada cambio de periodo, lo
  que reinicia la fase del pulso; escribir solo el byte bajo cuando el alto no
  cambia evitaría chasquidos en vibratos y barridos.
- La receta del timbal baja el nivel del canal wave por pasos a lo largo de la
  cola, pero solo se escriben sus registros del ataque.

## Licencia

MIT. Ver [LICENSE](LICENSE).

El repositorio contiene **sólo código**. No se versiona ni se distribuye material
derivado de ROMs comerciales: los logs de los tests y de `DemoSongs` son
sintéticos, y las conversiones de temas reales se quedan en tu máquina.
