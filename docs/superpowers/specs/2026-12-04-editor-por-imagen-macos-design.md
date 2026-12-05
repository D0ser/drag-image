# Diseño: editor por imagen con vista previa (macOS)

Fecha: 2026-12-04

## Intención

Hoy las opciones de proceso (fondo, HD, marca de agua y formato) se eligen antes, como ajustes globales, y se aplican a todo lo que llega al shelf. Al usuario le resulta incómodo: quiere decidir **por imagen** y **ver el resultado** antes de llevársela. Lo quiere **a demanda**, de modo que el envío normal siga siendo de un solo gesto.

## Objetivos

- Una ventana "Editar imagen" en el shelf de macOS con:
  - vista previa grande del resultado actual;
  - las cuatro opciones de la imagen: fondo, HD, marca de agua y formato;
  - el marcado manual de marcas de agua sobre la misma vista previa.
- Cada cambio de opción reprocesa la imagen y actualiza la vista previa, mostrando el progreso.
- "Listo" deja la imagen en el shelf con esas opciones, lista para arrastrar. "Cancelar" la deja como estaba.
- Formas de abrirla:
  - doble clic en una imagen del shelf;
  - "Editar…" en el menú contextual de la imagen;
  - "Editar en DragImage…" en el menú contextual de Chrome, que manda la imagen al shelf y abre el editor.

## No objetivos

- Windows y Linux. Se portarán después, copiando el de macOS ya aprobado.
- Abrir el diálogo siempre; solo se abre a demanda.
- Zoom, deshacer por pasos, recorte, ajustes de color.

## Anti-objetivos

- Que el envío normal (arrastrar o "Enviar al estante") cambie o pida un paso más.
- Que la ventana se bloquee mientras se procesa: el progreso se ve y se puede seguir cambiando opciones.
- Que "Cancelar" deje la imagen a medias o con regiones que el usuario no confirmó.

## Enfoques considerados

- **A. Ventana del shelf (elegida por el usuario).** Amplía el editor de marcas que ya existe (`WatermarkEditorWindow`) y reutiliza `startProcessing` y la caché de resultados. Sirve para cualquier imagen, incluidas las que llegan desde Finder.
- B. Diálogo dentro de la página en Chrome: solo serviría para imágenes web, las vistas previas tendrían que viajar reducidas por el límite de 1 MB, y la imagen igualmente tendría que pasar al shelf. Descartado.

## Diseño

### Ventana
- La ventana se llama "Editar imagen" y sustituye a la actual `WatermarkEditorWindow`, con su mismo estilo HUD Liquid Glass. "Marcar marca de agua…" del menú abre esta misma ventana.
- **Izquierda:** el lienzo que ya existe, con la vista previa aspect-fit y el dibujo de rectángulos. Las regiones guardadas se ven tenues y las nuevas son eliminables.
- **Derecha:** cuatro controles segmentados con los mismos textos que el shelf:
  - Fondo: Original / Blanco / Sin fondo;
  - HD: Off / 1× / 2× / 4×;
  - Marca: Off / Auto;
  - Formato: PNG / SVG.
- **Abajo:** el estado ("Procesando… n%", "Listo", el error o el aviso "No se detectó texto…") y los botones "Cancelar" (Esc) y "Listo" (Enter).
- Hay un botón "Borrar marcas", activo solo cuando hay rectángulos nuevos. Lanza el proceso con esas regiones y se mantiene la regla actual: las regiones solo se adoptan si el trabajo sale bien.

### Comportamiento
- Al abrir, la ventana toma una foto del estado del ítem: modos activos, `filePath`, `previewPath` y `regions`.
- Cambiar un control llama a `startProcessing` sobre el ítem con los modos nuevos. Si el resultado ya está en caché, aparece al instante. La ventana se suscribe al progreso y a la finalización de **ese** ítem y recarga la vista previa: `previewPath ?? filePath`, nunca un `.svg`.
- Mientras se procesa, se puede cambiar otra opción. El trabajo anterior se cancela, como ya hace `startProcessing`, y las regiones de un trabajo de marcado pendiente se conservan, como ya se arregló.
- **Listo:** cierra la ventana; el ítem queda como está. Si sigue procesando, el shelf termina el trabajo y muestra su progreso en la tarjeta, como hoy.
- **Cancelar / Esc / cerrar:** cancela el trabajo en curso y restaura la foto inicial del ítem (modos, ruta, vista previa y regiones). La restauración es inmediata porque la ruta inicial ya existe en disco.
- Si el ítem se quita del shelf mientras el editor está abierto, la ventana se cierra.

### Disparadores
- **Doble clic en la tarjeta:** `mouseDown` con `clickCount == 2` abre el editor. El arrastre sigue igual porque se dispara con `mouseDragged`.
- **Menú contextual de la tarjeta:** "Editar…" va arriba del todo. "Marcar marca de agua…" se queda y abre el mismo editor.
- **Chrome:**
  - Nueva entrada de menú contextual "Editar en DragImage…", junto a la actual "Enviar al estante flotante DragImage".
  - Envía la imagen igual que `SEND_TO_SHELF`, con un campo nuevo `openEditor: true`.
  - El mensaje `STAGE_FILE` hacia el helper lleva `openEditor: true` y el helper abre el editor sobre el ítem recién añadido.
  - Los modos iniciales son los ajustes globales de siempre.

### Casos límite (decisiones del diseñador)
- **Cancelar con un trabajo en curso:**
  - Cancela el trabajo y restaura la foto: modos, `filePath`, `previewPath`, `regions`, `activeJob = nil` y la tarjeta sin estado "ocupado".
  - Si al abrir ya había un trabajo del shelf en marcha, la foto es el último resultado terminado, y ese trabajo no se reanuda.
- **"Editar en DragImage…" desde Chrome:**
  - El ítem entra al shelf **sin procesar**, en Original, y el editor se abre con los controles en los ajustes globales sin lanzar nada.
  - El usuario pulsa un control para procesar.
  - Cancelar deja el ítem en el shelf como Original. No se borra, porque el usuario lo envió.
- **Rectángulos sin confirmar:**
  - Los rectángulos nuevos son un borrador. Solo "Borrar marcas" los envía.
  - Cambiar otra opción no los incluye, y siguen visibles como borrador.
  - Marca Auto y las regiones guardadas sí se combinan, como hoy.
- **Vista previa en SVG:**
  - Si no hay `previewPath` ni otro PNG que mostrar, se mantiene la última imagen mostrada, con el aviso "Vista previa no disponible para este formato".
- **Un solo editor a la vez:**
  - Abrir otro, ya sea por doble clic o desde Chrome, cierra el actual como si se hubiera pulsado "Listo" y abre el nuevo.

### Estado y notificaciones
- Hoy la finalización y el progreso de un trabajo actualizan la tarjeta y el pie del shelf. Se añade un aviso al controlador por cada cambio de progreso y por cada finalización de un ítem, y el editor abierto escucha el de su ítem (por ejemplo, un closure `onItemChanged` que el editor registra y retira al cerrar).

## A cargo de quien lo construya
- La geometría exacta de la ventana y de los controles, mientras siga el estilo HUD actual y quepa en una pantalla de portátil (unos 900×600 como punto de partida).
- Cómo se muestra el progreso sobre la vista previa: una capa con porcentaje, igual que en la tarjeta.
- Probarlo con el helper compilado, y documentar qué partes de la interfaz se verificaron y cuáles no.
