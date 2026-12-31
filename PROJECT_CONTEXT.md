# Contexto del Proyecto: `gtav-autodrive`

> **Propósito de este archivo:** Documento vivo de referencia para mantener el contexto técnico, arquitectónico y de progreso de `gtav-autodrive` entre diferentes sesiones y asistentes de IA.
> **Repositorio:** `borjabg/gtav-autodrive` (Licencia MIT)
> **Estado actual:** Planificación y diseño completados (pre-Fase 0; aún sin código implementado).

---

## 1. Visión y Filosofía del Proyecto

* **Objetivo:** Desarrollar un sistema de conducción autónoma **End-to-End (E2E) multimodal** (Visión + Telemetría) en **GTA V**.
* **Enfoque de aprendizaje:** Proyecto personal diseñado para aprender en profundidad cómo funcionan las redes neuronales aplicadas a control y visión artificial, entendiendo el *por qué* de cada cambio de arquitectura, datos o función de pérdida. Todo el diseño es vivo y revisable sobre la marcha, y el código lo implementa el propio autor con apoyo/revisión de la IA.
* **Principios clave:**
  * **Curriculum Learning:** Introducir una sola variable de complejidad por fase (carretera vacía → tráfico sin adelantar → adelantamientos → ciudad con GPS → semáforos → peatones → clima).
  * **Estructura dinámica:** La organización de carpetas se irá definiendo de forma orgánica según avance el desarrollo.
  * **Licencia y buenas prácticas:** Código propio bajo licencia MIT. Nunca subir binarios de terceros (como `ScriptHookV.dll`) ni datasets de vídeo al repositorio de GitHub.

---

## 2. Hardware, Software y Flujo de Trabajo

| Entorno | Especificaciones | Rol en el proyecto |
| :--- | :--- | :--- |
| **Sobremesa (Principal)** | Ryzen 7 5800X3D · RTX 3080 (10 GB VRAM) · 64 GB RAM | Ejecutar GTA V Legacy, grabar datasets sincronizados, entrenamiento principal en local e inferencia en tiempo real. |
| **Portátil (Desarrollo)** | Ryzen AI 7 350 · RTX 5060 Laptop (8 GB VRAM) · 32 GB RAM | Programación, análisis exploratorio de datos (EDA) y pruebas rápidas de arquitectura con muestras pequeñas. |
| **Google Drive** | Almacenamiento en la nube | Repositorio centralizado de datasets empaquetados (`.mp4` + `.parquet`) y checkpoints de modelos para no ocupar espacio físico en disco. |
| **Google Colab** | 200 unidades de computación/mes (conectable vía Antigravity CLI `agy` o extensión) | Reserva de cómputo para modelos pesados (ej. Fase 3C / Nivel 3 temporal) si se superan los 10 GB de VRAM locales. |

### Configuración del Juego y Mods
* **Versión del juego:** **GTA V Legacy Edition** (instalación independiente de la *Enhanced Edition*, que se mantiene limpia para GTA Online).
* **Seguridad:** Modo Historia exclusivamente, con **BattlEye desactivado** en el launcher para la versión Legacy.
* **Dependencias en GTA V:**
  * `ScriptHookV` (base para inyección de scripts).
  * `ScriptHookVDotNet` (v3, para desarrollar el mod propio en **C#**, compilado a `.dll` apuntando a `.NET Framework 4.8` / `net48`).
  * `Menyoo` o `Simple Trainer` *(opcional)* para pruebas manuales rápidas.
* **Control:**
  * **Grabación:** Mando físico de Xbox (leído directamente desde C# dentro del juego).
  * **Inferencia:** Mando virtual mediante `ViGEmBus` + librería `vgamepad` en Python (apagando/desconectando el mando físico durante las pruebas).

---

## 3. Diseño Técnico Inicial (Revisable)

### 3.1. Sensores: Cámara Frontal + Radar por Sectores
* **Cámara:** Única vista frontal fija (capó o parachoques) con FOV inmutable desde el día 1. El juego se ejecuta a **1080p y 60 FPS** para comodidad al conducir, pero Python submuestrea a **20 FPS** y guarda el vídeo a una resolución base de **`640x360`** (permitiendo luego experimentar con distintos recortes de cielo/capó y resoluciones menores al entrenar sin regrabar).
* **Radar vs. LiDAR:** Se elige un **Radar por sectores** implementado en C# (consulta directa de entidades en un radio determinado) frente a un LiDAR por *raycasting*.
  * *Motivo:* Aporta distancia, velocidad relativa y orientación (*heading*, clave para distinguir tráfico en sentido contrario en carreteras nacionales), con impacto casi nulo en FPS y sin los falsos positivos en pendientes de un LiDAR.
* **Esquema de telemetría "a futuro" (v1):** El script de C# exporta desde el principio los 6 bloques acordados vía JSON por UDP (y Python aplana el radar a columnas en `.parquet`):
  1. **Sincronización/grabación (metadatos):** `tick_id`, `timestamp_ms`, `is_recording`, `is_recovery`.
  2. **Acciones (targets, nunca inputs):** `steer` (`[-1, 1]`), `throttle` (`[0, 1]`), `brake` (`[0, 1]`), `handbrake` (`bool`).
  3. **Estado del vehículo (coordenadas locales, inputs Fase 1+):** `vel_forward`, `vel_right` (m/s), `yaw_rate` (rad/s), `target_speed` (m/s), `gear`.
  4. **Navegación/GPS (inputs Fase 3A+):** `gps_cmd` (`0`=recto, `1`=izq, `2`=der, `3`/`4`=cambio carril), `dist_to_turn` (opcional).
  5. **Evaluación/seguridad (métricas, nunca inputs):** `pos_x`, `pos_y`, `pos_z`, `heading`, `has_collided`, `is_on_road`, `health`.
  6. **Radar asimétrico de 12 sectores (radio máx. 100 m, inputs Fase 2A+):** enviado en UDP como lista de objetos cortos `[{"d", "v", "h", "t"}, ...]` (`dist`, `rel_speed`, `rel_heading_cos`, `entity_type`: `0`=vacío/`1`=vehículo/`2`=peatón) y aplanado en `.parquet` a `r0_dist`..`r11_type`. Sectores (`0°` = frente, `+` derecha, `-` izquierda): `0`: `[-6°, +6°]`, `1`: `[+6°, +18°]`, `2`: `[+18°, +35°]`, `3`: `[+35°, +65°]`, `4`: `[+65°, +115°]`, `5`: `[+115°, +155°]`, `6`: `[+155°, -155°]`, `7`: `[-155°, -115°]`, `8`: `[-115°, -65°]`, `9`: `[-65°, -35°]`, `10`: `[-35°, -18°]`, `11`: `[-18°, -6°]`.

### 3.2. Protocolo de Sincronización (C# ↔ Python)
Para evitar desfases entre vídeo, telemetría y mando, **Python actúa como reloj maestro** y los inputs del mando se leen dentro de C# (`Game.GetControlNormal`):
1. **Productor C# (60 Hz):** Envía en cada `Tick` un paquete **JSON ligero vía UDP** a `127.0.0.1:5005` (sin esperas ni colas). Incluye `tick_id` y `timestamp_ms`.
2. **Receptor Python (Hilo secundario):** Escucha `5005` y sobrescribe siempre una única variable `latest_telemetry` (patrón "último estado", latencia mínima).
3. **Bucle Maestro Python (20 FPS / cada 50 ms):** Captura pantalla con `dxcam`, lee `latest_telemetry` (verificando caducidad < 50 ms) y empareja ambos bajo un `frame_id` secuencial.
4. **Escritor Asíncrono (Hilo secundario):** Recibe los paquetes desde una cola en RAM, redimensiona a `640x360`, codifica el `.mp4` con **GOP corto** (ej. 1 *keyframe* cada 10–20 frames para permitir acceso aleatorio rápido al entrenar en PyTorch) y guarda el `.parquet` sin bloquear la cadencia de 20 FPS.
5. **Canal inverso UDP (`127.0.0.1:5006`):** Python → C# para comandos discretos de automatización (reiniciar circuito de pruebas, fijar clima, hora o densidad de tráfico).

### 3.3. Estrategia de Datos (Fase 1)
* **Volumen inicial:** 30–45 minutos a 20 FPS (~36.000–54.000 fotogramas), grabados en sesiones cortas de 5–8 minutos.
* **Split Train/Val:** Siempre por **sesiones completas** (nunca aleatorio por fotograma) para evitar *data leakage*.
* **Variedad de rutas:** ~30% autopista, ~45% nacional/secundaria, ~25% montaña con curvas cerradas, conducidas en ambos sentidos.
* **Maniobras de recuperación (15–20%):** Botón de pausa/reanudación en el mando para grabar *solo* la corrección de vuelta al centro del carril, nunca el desvío intencionado.
* **Balanceo y Augmentation:** Submuestreo de rectas y/o pérdida ponderada por ángulo de giro. **Evitar *Horizontal Flip*** (espejo) por la asimetría de la circulación por la derecha.

### 3.4. Arquitectura Base en PyTorch (Fase 1 — Nivel 2)
* **Rama Visual:** `ResNet-18` preentrenada (ImageNet) con *Global Average Pooling* (permite variar la resolución de entrada sin tocar la arquitectura).
  * **Frame Stacking (Nivel 2):** 4 fotogramas RGB apilados = **12 canales de entrada**. La primera capa (`conv1`) se inicializa repitiendo los pesos RGB originales 4 veces y dividiéndolos por 4. Al grabar a 20 FPS, se experimentará con distintos *strides* temporales (ej. `[t, t-2, t-4, t-6]` o `[t, t-3, t-6, t-9]`) para ampliar la ventana temporal sin añadir canales.
  * Proyección lineal final de `512 -> 128` para no ahogar la rama de telemetría.
* **Rama Telemetría (MLP):** `Linear(N, 64) -> LayerNorm -> SiLU -> Linear(64, 64) -> LayerNorm -> SiLU` con entradas normalizadas. *Nota:* No incluir el ángulo de volante del fotograma anterior para evitar *Causal Confusion*.
* **Fusión y Salida:** Concatenación (`192`) → `Linear(192, 128) -> SiLU -> Dropout(0.2) -> Salidas` (`steer` $\in [-1, 1]$ con `tanh`; `pedal` combinado $\in [-1, 1]$ con `tanh` o `throttle`/`brake` separados).
* **Entrenamiento:** `SmoothL1Loss` ponderada ($w_{\text{steer}} > w_{\text{pedal}}$, ej. `2.0–3.0` vs `1.0`), `AdamW`, `CosineAnnealingLR` y precisión mixta (`torch.amp` / FP16).

### 3.5. Estrategia de Evaluación
* **Open-Loop (Filtro rápido offline):** MAE desglosado (rectas vs. curvas cerradas), error en clips de recuperación y vídeo de inspección con superposición de giro real vs. predicho.
* **Closed-Loop (Evaluación real en GTA V):** 2–3 circuitos de prueba fijos (nunca usados en entrenamiento) reiniciables automáticamente vía UDP.
  * *Métricas:* Distancia hasta fallo/intervención (DBI), % de ruta completada, tiempo fuera de carril/asfalto, suavidad (*jitter* de dirección), adherencia a la velocidad objetivo y colisiones.

---

## 4. Hoja de Ruta por Fases (Hitos)

- [ ] **Fase 0 — Cimientos (Sin IA):** Mod C# (telemetría + control de mundo), grabador Python sincronizado, verificación de latencia con vídeo de barras, test básico de `vgamepad` y calibración de *deadzone* (`vgamepad` ↔ `Game.GetControlNormal`).
- [ ] **Fase 1 — Carretera vacía:** Autopista y nacional, mediodía fijo, despejado, tráfico `0.0`. Modelo Nivel 2 (*Frame Stacking* + MLP). Criterio: completar circuito largo manteniendo carril y velocidad objetivo.
- [ ] **Fase 2A — Tráfico sin adelantar:** Autopista/nacional con tráfico progresivo. Control de crucero adaptativo (distancia de seguridad y frenada a cero).
- [ ] **Fase 2B — Adelantamientos:** Activación del radar trasero/lateral en el modelo para cambios de carril y adelantamientos seguros.
- [ ] **Fase 3A — Ciudad vacía + GPS:** Calles urbanas sin tráfico ni peatones. *Conditional Imitation Learning* (CIL) inyectando comandos de giro del GPS.
- [ ] **Fase 3B — Semáforos:** Detección y respeto de semáforos (gestión de paradas completas y reanudación).
- [ ] **Fase 3C — Ciudad viva:** Tráfico urbano y peatones progresivos. Salto a **Nivel 3 (Memoria temporal: CNN + GRU/Transformer)** apoyado en Colab si es necesario.
- [ ] **Fase 4 — Robustez (Opcional):** Clima dinámico (lluvia, niebla, noche) y generalización a otros vehículos.

---

## 5. Decisiones Pendientes (Antes de iniciar Fase 0)

1. ~~Definir el **esquema exacto de columnas** del paquete JSON / `.parquet`~~ *(Completado: esquema v1 con radar asimétrico de 12 sectores).*
2. Elegir el **coche base único** (sedán o compacto neutro en GTA V, ej. *Asea* o *Tailgater*) y las coordenadas exactas de los circuitos de evaluación *Closed-Loop* (se puede definir ya dentro del juego al probar el mod de Fase 0).

---

## 6. Registro de Cambios y Experimentos (Changelog)

* **`2026-12-28`:** Creación del repositorio `borjabg/gtav-autodrive` (MIT) y cierre del documento inicial de planificación y arquitectura.
* **`2026-12-30`:** Revisión del documento inicial: definido flujo C# compilado a `.dll` (`net48`) en modo acompañamiento, `.mp4` con GOP corto, *stride* temporal en *Frame Stacking*, calibración de *deadzone* (`vgamepad` ↔ `Game.GetControlNormal`) en Fase 0 y esquema v1 de telemetría + radar asimétrico de 12 sectores.