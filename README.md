# MKV Prep

Aplicación nativa de escritorio para preparar películas MKV en Windows. El nombre es provisional. La edición de pistas, la creación de audio compatible y la verificación forman parte del mismo trabajo.

La interfaz en inglés utiliza un tema oscuro predeterminado, aplicado también a los editores de audio, perfiles y previsualización.

## Ejecutar en Windows

Abrí `artifacts/MkvPrep-win-x64/MkvPrep.exe` si ya se publicó el proyecto. El ejecutable y sus archivos acompañantes deben quedar juntos. La publicación requiere .NET Desktop Runtime 10 para Windows x64 y las herramientas externas indicadas abajo.

### Dependencias

| Dependencia | Versión en el equipo de desarrollo | Uso |
|---|---|---|
| .NET SDK | 10.0.405 | Compilación |
| .NET Desktop Runtime | 10.0.x, Windows x64 | WPF |
| MKVToolNix | 104.0 x64 | Identificación, mux y extracción de metadatos |
| FFmpeg y FFprobe | 7.1.1 | Audio derivado, inspección y validación |
| VLC | 3.0.24 x64 | Previsualización local |
| LibVLCSharp.WPF | 3.10.2 | Integración del reproductor (NuGet) |

Los ejecutables se detectan en `PATH` y ubicaciones conocidas de Windows. Desde **Tools…** se pueden indicar las rutas exactas. El reproductor busca VLC instalado y admite la variable `MKVPREP_VLC_DIR` que apunta a su carpeta con `libvlc.dll`, `libvlccore.dll` y `plugins`. La edición y el procesamiento funcionan aunque VLC no esté instalado.

Para preparar el equipo en otra PC:

1. Instalar [.NET Desktop Runtime 10](https://dotnet.microsoft.com/download/dotnet/10.0), x64.
2. Instalar [MKVToolNix](https://mkvtoolnix.download/downloads.html#windows), [FFmpeg](https://ffmpeg.org/download.html) con FFprobe y, para la previsualización, [VLC](https://www.videolan.org/vlc/), x64.
3. Abrir la aplicación y revisar las cuatro rutas en **Tools…** si la detección automática no las encuentra.

La aplicación procesa archivos locales y no requiere conexión para ejecutar un trabajo. Los perfiles, las rutas configuradas y los resultados de trabajos se guardan en `%LOCALAPPDATA%\MkvPrep`. La cola pendiente se mantiene en memoria durante la sesión.

## Compilar, publicar y probar

Instalá el SDK .NET 10 x64 si todavía no está presente. Durante el desarrollo se instaló el SDK oficial sin administrador bajo `%LOCALAPPDATA%\MkvPrepDev\dotnet`. No es necesario modificar el `PATH` para usar el script del proyecto.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test -Publish
```

Esto compila la solución, ejecuta las pruebas sintéticas y publica la versión Windows x64 en `artifacts/MkvPrep-win-x64`. Para compilar solamente, omití los parámetros. También se puede ejecutar `dotnet build MkvPrep.sln` desde una terminal que tenga un SDK adecuado.

Para habilitar E-AC3 7.1 experimental o E-AC3 Atmos, obtené o compilá las herramientas externas siguiendo `tools/experimental-eac3/THIRD-PARTY.txt` y `tools/experimental-joc/THIRD-PARTY.txt`. Colocá los ejecutables en sus carpetas correspondientes antes de publicar con el script. Los avisos y licencias de terceros están en `licenses/` y `tools/`.

La prueba independiente del reproductor requiere VLC x64 y una sesión de escritorio Windows:

```powershell
dotnet run --project tests/MkvPrep.PreviewTests
```

## Flujo de uso

1. Abrí o arrastrá un MKV y esperá la identificación de pistas. Podés mantener diferentes proyectos abiertos en pestañas, añadir archivos al proyecto actual o crear proyectos nuevos con `+`. La pestaña **Tracks** representa el plan editable de salida.
2. Identificá las pistas por los IDs del proyecto y los distintivos de color de video, audio, subtítulos y origen. La columna **Codec** muestra el identificador habitual y la descripción que proporciona MKVToolNix, además de un símbolo de la familia de audio cuando está disponible. Las variantes Atmos y DTS:X se indican cuando las herramientas las detectan. Los IDs siguen siendo únicos aunque haya múltiples archivos fuente; las pistas generadas indican su ID de origen. Incluí o excluí pistas con un clic. Para cambiar el idioma, pulsá su código en la tabla y buscá el idioma y la región (por ejemplo `es-AR`, `es-419` o `zh-Hant-TW`). La etiqueta BCP 47 completa queda visible y se conserva al remultiplexar si la dejás intacta. También podés cambiar nombre, flags, orden o desfase.
3. Para generar audio compatible, seleccioná una pista de audio fuente y usá **Generate audio…**. El valor inicial es E-AC3 a 640 kbps con los canales de la fuente. Los encoders disponibles pueden incluir AC3, E-AC3, AAC, Opus, MP3 y FLAC; la lista de bitrate ofrece opciones comprobadas con FFmpeg para el codec, el layout, los canales y la frecuencia de muestreo seleccionados. FLAC usa bitrate automático. Podés crear varias derivadas. La aplicación mantiene la pista fuente incluida hasta que la excluyas explícitamente.
4. Importá pistas externas de audio, video o subtítulos compatibles con MKVToolNix. Ajustá el idioma y el nombre. El desfase está expresado en milisegundos y los valores positivos retrasan la aparición de los subtítulos.
5. Usá **Preview…** para reproducir las pistas fuente incluidas en el plan y probar ajustes de sincronía. Las derivadas pendientes de generación no figuran entre los audios reproducibles. Los selectores distinguen los archivos externos. **Apply** se habilita cuando hay cambios de desfase pendientes; cerrar la ventana descarta los que no hayas aplicado.
6. Si querés evaluar compatibilidad, creá un perfil propio desde **Profiles…** y seleccionalo. Las capacidades se pueden dejar sin especificar. Los indicadores evalúan las reglas del perfil y pueden mostrar estado desconocido.
7. Revisá en **Tracks** los capítulos, adjuntos y etiquetas que se conservarán. En **Output**, elegí la ruta, el nombre y la verificación. El botón de la esquina inferior derecha permanece disponible desde cualquier pestaña: **Start multiplexing** inicia el trabajo; mientras otro se ejecuta, **Add to queue** permite preparar el siguiente. La cola global **Job queue** está accesible desde la cabecera.
8. Elegí la comprobación completa (predeterminada), rápida o ninguna. La rápida verifica estructura y metadatos y omite la lectura de todos los paquetes comprimidos. Podés cambiar el modo del trabajo activo desde la etapa **Verifying** mientras esté pendiente. El resultado indica la comprobación realizada o si se omitió.

### E-AC3 7.1 experimental

Al conservar los ocho canales de una fuente con layout 7.1 estándar y elegir E-AC3, se ofrece un codificador experimental basado en [md71](https://github.com/HG3112/md71), con salida a 48 kHz y bitrates totales comprobados de 640, 768, 1024 y 1536 kbps. El resto de las configuraciones conserva el codificador habitual. Se muestra una advertencia en el diálogo de audio y al confirmar el trabajo. La pista generada no contiene objetos Atmos.

Se verificaron el encabezado de las tramas, el bitrate combinado, la correspondencia de los ocho canales con tonos individuales y los timestamps antes de multiplexar, además de verificar por completo un MKV sintético resultante. Se probó también una muestra TrueHD 7.1 de las pruebas de FFmpeg. La compatibilidad con receptores y televisores físicos todavía requiere comprobación.

### E-AC3 Atmos

Si tenés una instalación de [Dolby Encoding Engine](https://professional.dolby.com/product/media-processing-and-delivery/dee--dolby-encoding-engine/) con licencia válida, apuntá a su `dee.exe` desde **Tools → Dolby Encoding Engine (optional)**. MKV Prep usa la plantilla `xml_templates/encode_to_atmos_ddp/atmos_mezz_encode_to_atmos_ddp_ec3.xml` de esa instalación. Seleccioná una pista TrueHD Atmos de 48 kHz, abrí **Generate audio…** y elegí **E-AC3 Atmos** en **Output codec**. Después elegí **Dolby Encoding Engine** en **Encoder**. Cuando DEE está deshabilitado, el diálogo indica qué falta. Podés elegir entre 384, 448, 576, 640, 768 y 1024 kbps. La app recomienda 768 kbps. MKV Prep usa oadec para exportar un máster DAMF temporal y le pasa el `.atmos` directamente a DEE, que valida su propia licencia al ejecutar el trabajo.

**JOCForge** sigue disponible en **Encoder** con la etiqueta **Experimental** cuando están instaladas sus herramientas. Genera una base 5.1 a 1024 kbps más la información espacial JOC. [oadec](https://github.com/blast1see/oadec) exporta la escena a ADM y [JOCForge](https://github.com/chyinan/JOCForge) la codifica. La reproducción de los objetos de esa pista depende del equipo.

MKV Prep comprueba las tramas JOC, los metadatos de objetos y la sincronización antes de multiplexar, incluso si se omite la verificación del MKV final. La conversión falla si la pista de origen tiene discontinuidades que el codificador no puede reproducir. El máster ADM temporal puede ocupar decenas de GB en una película. La pista TrueHD sigue incluida en el plan por defecto. Los ejecutables, los avisos de licencia y el código fuente de oadec acompañan la publicación en `tools/experimental-joc`.

El análisis de sonoridad y la codificación muestran avance medido por separado. La codificación muestra el audio procesado a partir de los cuadros que confirmó JOCForge. La versión incluida mantiene un registro incremental de los cuadros validados para evitar releer todo el historial con cada cuadro nuevo. También agrupa las escrituras mediante la caché del sistema. Al terminar, verifica el historial y el archivo completo y sincroniza su escritura antes de exponerlo. Los temporales se crean junto al destino elegido.

### Exportar un máster Atmos

Algunos televisores y barras pueden reproducir solo el audio 5.1 de una pista creada con JOCForge aunque sus datos JOC pasen la verificación por software. Si necesitás probar un codificador autorizado, seleccioná una pista fuente TrueHD Atmos de 48 kHz y usá **Export Atmos master…**. MKV Prep exporta un conjunto DAMF en una carpeta nueva. Conservá juntos los archivos `.atmos`, `.atmos.metadata` y `.atmos.audio`.

Abrí el archivo `.atmos` en un codificador que admita DAMF, como [Dolby Media Encoder](https://professionalsupport.dolby.com/s/dolby-media-encoder), y elegí Dolby Digital Plus con Atmos. Después usá **Import tracks…** para agregar el `.ec3` o el archivo de audio compatible generado. El máster arranca en cero. Si la pista de origen tenía un desfase o el codificador añadió retardo, revisá la sincronización y aplicá el ajuste en **Delay (ms)**. La exportación requiere oadec y espacio para el audio descomprimido.

## Arquitectura y conservación

- `src/MkvPrep.Core` contiene el modelo del origen, el plan editable, la inspección, los perfiles, el procesamiento y la validación. Los identificadores MKVToolNix y FFprobe se correlacionan mediante metadatos y evidencia de codec; una identidad ambigua se deja sin resolver.
- `src/MkvPrep.App` contiene la interfaz WPF, la cola secuencial, edición de pistas, preferencias y la ventana LibVLCSharp.
- `tests/MkvPrep.Tests` contiene pruebas reproducibles con archivos sintéticos de pocos segundos generados de forma local.
- `tests/MkvPrep.PreviewTests` contiene la prueba WPF con LibVLC real, SRT de prueba y búsqueda de posición.

## Resultados de pruebas en el equipo

La solución se compiló con .NET 10 en Windows x64 sin advertencias ni errores, en Debug y Release. La ventana principal abrió un MKV sintético por ruta Unicode y presentó cinco pistas, el capítulo y adjunto en el árbol de accesibilidad de Windows. La versión publicada también abrió el archivo, mostró y confirmó el resumen desde la interfaz, ejecutó la copia directa y produjo un resultado idéntico según SHA-256.

La suite de integración superó la inspección y correlación de IDs (incluidos casos ambiguos), SRT Unicode y codificaciones heredadas, perfil A–D y persistencia, selección de audio diferente del primero, FLAC 5.1 a E-AC3 640 kbps y FLAC estéreo a AC3, descarte de SDH, subtítulos externos con desfases de +200 y −200 ms, capítulo conservado, adjunto conservado y omitido, duplicado íntegro, remux de SRT en video sin audio, validación de paquetes y metadatos, restricciones de 7.1, destino existente, espacio insuficiente simulado, cancelación y fallo de proceso. Se comprobó el SHA-256 del archivo fuente antes y después de los trabajos.

Las pruebas de previsualización reprodujeron un MKV sintético, seleccionaron una segunda pista de audio, cargaron dos SRT alternativamente, ajustaron y guardaron desfases de +350 y −200 ms, pausaron, buscaron otra posición y cerraron el reproductor. VLC activó decodificación por hardware D3D11VA y emitió advertencias de salida de audio y de asignación de imagen; la audición y fidelidad visual quedan por comprobar.

FFmpeg se usa para codificar exclusivamente la pista derivada seleccionada. Un MKA pequeño por pista de audio y copias temporales Unicode de SRT alimentan una única multiplexación final con mkvmerge. Para un plan sin modificaciones se admite una copia directa verificada.

La aplicación usa argumentos de proceso estructurados, evita sobrescribir rutas existentes, mantiene los archivos de entrada abiertos en modo de lectura, verifica espacio estimado y genera una salida provisional en el volumen destino. La publicación con el nombre final ocurre después de la comprobación seleccionada. Si mkvmerge termina y la comprobación posterior encuentra una discrepancia, el resultado queda disponible con el sufijo `(unverified)` para su revisión. Si el multiplexado falla o se cancela, se limpian los archivos temporales del trabajo y el origen se conserva.

En remux se verifican los codecs, metadatos de pista y extradata expuestos por FFprobe y MKVToolNix, así como hashes SHA-256 de paquetes comprimidos, cantidad, flags y timestamps, con tolerancias basadas en la escala temporal de cada pista. Se revisan los capítulos y adjuntos conservados. La comparación se hace por pista con lectura secuencial y registros binarios temporales pequeños en relación con el tamaño de una película. El hash de archivo completo se utiliza solamente en copia directa, donde se espera una copia byte a byte.

La etapa de validación completa relee los paquetes de referencia y los del resultado. En un remux muy grande, esta lectura puede sumar un tiempo significativo al multiplexado. Un número de paquete en un error identifica su posición dentro de una pista comprimida, no un offset de archivo ni un cuadro de video necesariamente. La validación rápida evita esta lectura completa y presenta un estado de comprobación rápida, diferenciado del resultado verificado por integridad. Si una verificación completa detecta una discrepancia, el archivo multiplexado queda disponible con un nombre inequívoco y el registro explica el resultado.

### Límites conocidos

- Los elementos de Matroska o los códecs que las herramientas no permiten identificar de manera fiable pueden generar un estado fallido o impedir la validación. No se recodifica el video para resolver estos casos.
- HDR10, HDR10+, Dolby Vision, DTS-HD y Atmos requieren pruebas con muestras autorizadas y específicas de cada formato. La detección de metadatos disponibles no equivale a haber verificado todos esos formatos de extremo a extremo.
- Las pistas derivadas AC3, E-AC3, AAC, Opus y MP3 usan compresión con pérdida, y FLAC usa compresión sin pérdida del audio PCM entregado al encoder. Se conservan los canales cuando el encoder lo permite. Si se solicita un número menor, el usuario debe elegirlo expresamente. Una conversión necesaria de frecuencia de muestreo se muestra en el diálogo.
- Los subtítulos PGS se conservan como gráficos; no hay OCR. El desfase constante está implementado. La corrección lineal de drift queda para una mejora posterior.
- Los IDs internos del reproductor y de MKVToolNix tienen espacios distintos. La previsualización utiliza las pistas fuente identificadas e incluidas en el plan y las pistas externas reproducibles. Las pistas que se van a generar se excluyen de la previsualización hasta que existan en un archivo.
- No se han probado películas reales de 20–100 GB. Las pruebas se limitan a los archivos sintéticos generados por el proyecto y no incluyen material audiovisual de terceros.
- Los archivos generados durante pruebas de diagnóstico del motor se encuentran en `artifacts/pipeline-fixture`; no son parte de la distribución de la aplicación. La suite principal conserva sus carpetas de fixtures en `%TEMP%` para facilitar la inspección de fallos.

## Fuentes y licencias

El código de la aplicación usa las interfaces documentadas de las herramientas. Esta publicación local requiere los ejecutables habituales de MKVToolNix, FFmpeg, FFprobe y las bibliotecas nativas de VLC instalados desde fuentes confiables y sujetos a sus respectivas licencias. Para generar E-AC3 7.1 incluye únicamente el ejecutable experimental `ffmpeg_eac371.exe` de md71, con su fuente y licencia LGPL 2.1 en `tools/experimental-eac3`. Consulta los avisos de [MKVToolNix](https://mkvtoolnix.download/source.html), [FFmpeg](https://ffmpeg.org/legal.html) y [VLC](https://www.videolan.org/legal.html) antes de redistribuirlos. El paquete administrado LibVLCSharp.WPF está disponible bajo LGPL; se distribuye separadamente y sus avisos acompañan la publicación.

Referencias de implementación:

- [mkvmerge](https://mkvtoolnix.download/doc/mkvmerge.html) y [mkvextract](https://mkvtoolnix.download/doc/mkvextract.html).
- [FFmpeg](https://ffmpeg.org/ffmpeg.html), [FFprobe](https://ffmpeg.org/ffprobe.html) y [formatos](https://ffmpeg.org/ffmpeg-formats.html).
- [LibVLCSharp](https://docs.videolan.me/libvlcsharp/docs/getting_started.html) y [MediaPlayer](https://docs.videolan.me/libvlcsharp/api/LibVLCSharp.Shared.MediaPlayer.html).
- [Instalación del SDK de .NET](https://learn.microsoft.com/dotnet/core/tools/dotnet-install-script).
