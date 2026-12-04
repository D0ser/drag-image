# Diseño: quitar marcas de agua (auto + manual) y exportar a SVG

Fecha: 2026-12-04

## Intención

DragImage ya tiene dos IA locales y de código abierto en el worker de Python (`native-host/bg_worker.py`): quitar fondo (rembg `isnet-general-use`) y mejora HD (upscayl-ncnn `high-fidelity-4x`). El usuario quiere dos capacidades más, con las mismas reglas: locales, de código abierto y **rápidas** (la lentitud es un motivo para descartar una opción).

1. **Quitar marcas de agua**: primero de forma automática; lo que el automático no limpie, el usuario lo marca a mano en el shelf y se vuelve a limpiar.
2. **Imagen a SVG**: obtener un vector a partir de una imagen.

## Objetivos

- Marca de agua automática para marcas con texto (el caso más común), en alrededor de 1–2 s por imagen en CPU.
- Marca manual: en el shelf, abrir la imagen, dibujar uno o varios rectángulos y borrarlos con IA. Se puede repetir sobre el resultado anterior.
- Salida SVG opcional y a color, que se arrastra desde el shelf como cualquier otro archivo.
- Todo debe funcionar igual en los tres helpers: macOS (Swift), Windows (C#/WPF) y Linux (C/GTK).

## No objetivos

- Detectar automáticamente logos sin texto o marcas repetidas por toda la foto. Para esos casos está el modo manual.
- Un editor de imagen completo: no habrá pincel, deshacer por pasos, zoom avanzado ni capas. Solo rectángulos.
- Editar el SVG.

## Anti-objetivos (cosas que harían fallar el trabajo aunque "funcione")

- Que la eliminación de marcas tarde varios segundos en imágenes normales, o que el tiempo crezca con la resolución. LaMa trabaja solo sobre recortes.
- Que el worker deje de servir al resto de modos si faltan los modelos nuevos. Si no están, esos modos fallan con un mensaje claro y el resto sigue funcionando.
- Que se pierda resolución en la foto: fuera de la zona borrada, cada píxel debe quedar idéntico al original.

## Enfoques considerados

**Dónde se marca la zona a mano:**
- **A. Editor en el shelf de cada helper (elegido por el usuario).** El flujo ocurre donde ya se trabaja, con el estilo Liquid Glass, y sirve también para archivos arrastrados desde el escritorio. Coste: se implementa tres veces (unas 150–250 líneas por helper).
- B. Página editora en la extensión de Chrome: se hace una sola vez, pero los mensajes nativos hacia Chrome se cortan en 1 MB (las fotos grandes no pasan) y no cubre archivos que no vienen del navegador. Descartado.
- C. Una ventana en Python con tkinter, la misma para todos: en el Mac del usuario el Python de Homebrew no trae `_tkinter`. Descartado.

**Modelo de relleno:** LaMa (Apache-2.0), elegido por calidad. MI-GAN es más ligero, pero con peor calidad; queda como alternativa si LaMa resultara lento.

**Detección automática:** el detector de texto de PaddleOCR en ONNX (Apache-2.0) con onnxruntime, que ya está instalado. Se descartó Florence-2 (como hace WatermarkRemover-AI) porque es demasiado pesado y lento en CPU.

**Vectorización:** vtracer (MIT): rápido, a color y disponible con pip. Se descartó Potrace por ser GPL y solo blanco y negro.

## Decisiones fijadas

### Popup y ajustes (extensión)
- Ajuste nuevo `watermarkMode`: `off` | `auto`, por defecto `off`.
- Ajuste nuevo `outputFormat`: `png` | `svg`, por defecto `png`.
- Ambos tienen funciones `normalize*` en `src/utils.js` que siguen el patrón de `normalizeBgMode`/`normalizeEnhanceMode`, controles segmentados en el popup y mensajes `SET_WATERMARK_MODE` / `SET_OUTPUT_FORMAT` que `background.js` reenvía al helper, igual que hoy con `SET_BG_MODE` y `SET_ENHANCE_MODE`. Los tests de `tests/utils.test.js` se amplían.

### Protocolo del worker (JSON por línea, sin romper el actual)
La petición acepta tres campos opcionales nuevos:
- `watermark`: `"off"` | `"auto"`.
- `regions`: lista de `[x, y, w, h]` en píxeles de la imagen de entrada (después de `exif_transpose`). Si llega, se borran esas zonas (modo manual), además del automático si `watermark == "auto"`.
- `format`: `"png"` | `"svg"`. Con `svg`, `output` termina en `.svg`.
- Con `svg`, el worker escribe también un PNG hermano (mismo nombre, extensión `.png`) y lo devuelve en un campo nuevo `preview` del evento `done`. Los helpers usan `preview` para la miniatura y `output` para arrastrar (WPF y GTK no muestran SVG). Decisión del diseñador.
Faltar un campo equivale a `off` / sin regiones / `png`, así que los helpers viejos siguen funcionando.

### Orden de proceso en el worker
marca de agua → (el orden actual se mantiene: mejora HD → fondo) → SVG (vtracer).
La marca de agua va primero porque el resto de pasos la "fijarían". El orden actual entre mejora y fondo no se cambia, para no alterar lo que ya obtienen los usuarios (decisión del diseñador). El SVG va al final; si el fondo es transparente, vtracer respeta el alfa.

### Algoritmo de marca de agua
1. Máscara: unión de las cajas que detecta PaddleOCR (modo auto) y las `regions` manuales, con unos píxeles de margen.
2. Por cada grupo de cajas cercanas se toma un recorte con margen de contexto, se escala a 512×512, se pasa por LaMa y el resultado se pega de vuelta **solo dentro de la máscara** (con un borde suavizado). El resto de píxeles no se toca.
3. Zonas grandes: si el recorte con contexto es mayor de 512 px, se reduce a 512, se rellena y se vuelve a escalar. En marcas muy grandes el relleno puede quedar algo suave; se prioriza la velocidad, como pidió el usuario (decisión del diseñador).
4. Si el modo auto no encuentra nada, la imagen pasa sin cambios y el resultado lo indica (`engine` incluye `wm:none`), para que el shelf pueda sugerir el modo manual.

### Modelos y descarga
- LaMa: `lama_fp32.onnx` de `Carve/LaMa-ONNX` (≈208 MB, entrada fija 512).
- Detector: PP-OCR det en ONNX ligero (la versión v3/v4 mobile, de pocos MB; no la server de 84 MB).
- Se descargan la primera vez a `~/.dragimage/models/` con la `_download_atomic` que ya existe, y se incluyen en `--warmup`.
- `vtracer` se añade a los dos `requirements.txt`.
- Se añaden avisos de licencia de terceros, igual que en el último commit.

### Shelf (en los tres helpers)
- **Menú contextual de cada imagen:** añadir "Marca de agua: Off / Auto", "Formato: PNG / SVG" y "Marcar marca de agua…". Hoy el menú tiene "bg", "enh" y "rm". La clave de caché pasa a `bg|enh|wm|fmt|hash(regiones)`.
- **Editor manual "Marcar marca de agua…":** una ventana o panel con la imagen actual ajustada a la vista. Arrastrar crea rectángulos semitransparentes y hacer clic en uno lo elimina. Botones "Borrar marcas" y "Cancelar". Al confirmar, los rectángulos se convierten a píxeles de la imagen **original** y se lanza el trabajo con `regions`. Decisión del diseñador:
  - Cada ítem guarda la lista de regiones y cada nuevo marcado **se suma** a ella. El trabajo **siempre** parte de `originalPath` con todas las regiones más el modo automático si está activo, y después aplica fondo, HD y SVG como hoy, así que nada se procesa dos veces.
  - El editor muestra el resultado actual del ítem, pero mapea las coordenadas a las del original por proporción (el fondo y la HD no mueven la geometría, solo la escala), y dibuja las regiones ya guardadas. Se puede repetir hasta dejarlo limpio.
- **Arrastres desde la página:** hoy también pasan por el shelf (`SEND_TO_SHELF` en `content.js`/`background.js` con `bgMode`/`enhanceMode`). Los dos ajustes nuevos viajan por el mismo camino; no hay un flujo aparte.
- **Salida SVG:** el archivo que se arrastra es el `.svg`; la miniatura del shelf sigue siendo el PNG (WPF y GTK no muestran SVG de forma nativa). El nombre lleva el sufijo `_vector`, y la limpieza de marca lleva `_limpia`.

## A cargo de quien lo construya
- Los parámetros de vtracer (preset y `filter_speckle`) y del detector (umbral) se ajustan probando con imágenes reales.
- Los detalles de UI de cada helper, mientras sigan el estilo actual de cada uno.
- vtracer 1.0.0 tiene una rueda `abi3` para macOS arm64 (comprobado), así que funciona en el venv del instalador (Python ≤3.13, ya que onnxruntime no tiene rueda para 3.15). Su API cambió en la 1.0: quien lo construya fija la versión en `requirements.txt` y usa la función que corresponda (`convert_raw_image_to_svg` en 0.6.x o la nueva de 1.0). Si vtracer no se pudiera importar, la opción SVG falla con un mensaje claro y el resto sigue funcionando.
- Elegir el archivo exacto del detector y verificar su licencia y su hash.
