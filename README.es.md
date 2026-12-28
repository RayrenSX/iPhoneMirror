## 🚨 `mirract[.]app` es un sitio falso. No descargues nada de allí.

El archivo `Mirract.v1.8.5b.zip` que distribuye este sitio contiene un ejecutable muy sospechoso. **No ejecutes el archivo `Mirract.exe` de ese paquete ni le concedas permisos de administrador.**

Evita también las descargas de `iphonemirror[.]cn`. Ninguno de los dos sitios está vinculado a Mirract.

**[Descarga la versión oficial en GitHub Releases](https://github.com/RayrenSX/iPhoneMirror/releases)** · [Sitio oficial · mirract.cn](https://mirract.cn/)

---

<p align="center">
  <img src="src/App/Assets/mirract.png" width="96" alt="Icono de Mirract">
</p>

<h1 align="center">Mirract</h1>

<p align="center">
  <strong>Duplica y controla tu iPhone y iPad en Windows.</strong><br>
  USB y AirPlay · Audio del sistema · Varios dispositivos · Grabación y transmisión
</p>

<p align="center">
  <a href="docs/releases/README.md"><img src="https://img.shields.io/badge/version-1.8.5-2763CA" alt="1.8.5"></a>
  <a href="https://github.com/RayrenSX/iPhoneMirror/actions/workflows/windows-build.yml"><img src="https://img.shields.io/github/actions/workflow/status/RayrenSX/iPhoneMirror/windows-build.yml?branch=main&label=build" alt="Compilación de Windows"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0--only-3DA639.svg" alt="GPL-3.0-only"></a>
  <a href="https://qm.qq.com/q/3mQLkBm7gs"><img src="https://img.shields.io/badge/QQ-1050045279-12B7F5?logo=qq&amp;logoColor=white" alt="Grupo de QQ 1050045279"></a>
</p>

<p align="center">
  <a href="https://mirract.cn/">Sitio oficial · mirract.cn</a> · <a href="#descarga">Descarga</a> · <a href="#inicio-rápido">Inicio rápido</a> · <a href="#métodos-de-control-y-requisitos">Requisitos de control</a> · <a href="#compilar-desde-el-código-fuente">Compilar</a> · <a href="docs/en/USER_GUIDE.md">Guía de uso</a> · <a href="docs/en/DONATE.md">Apoyar</a>
</p>

<p align="center"><a href="README.en.md">English</a> · <a href="README.zh-CN.md">简体中文</a> · <a href="README.zh-HK.md">繁體中文（香港）</a> · <a href="README.zh-TW.md">繁體中文（台灣）</a> · <a href="README.ja.md">日本語</a> · <strong>Español</strong></p>

![Ventana principal de Mirract](docs/images/user-guide/mirract-main.jpg)

Mirract es una herramienta de código abierto para duplicar la pantalla del iPhone / iPad en Windows. Conéctate por USB o por AirPlay en la red local para llevar el video y el audio del sistema a tu computadora, y añade control con mouse y teclado, ventanas independientes, grabación o transmisión según lo necesites. El contenido duplicado se procesa localmente, sin pasar por la nube.

## Comunidad

Únete a nuestro grupo de QQ para compartir tu experiencia, hacer preguntas y comentar ideas para nuevas funciones.

[**Grupo de QQ: 1050045279**](https://qm.qq.com/q/3mQLkBm7gs)

## Descarga

**Windows 10 / 11 x64** · Windows ARM64 no es compatible por ahora · Incluye el entorno de ejecución de .NET y el administrador de drivers

| Versión | Instalador | Portátil | Verificación | Cambios |
| --- | :---: | :---: | :---: | :---: |
| **Estable (recomendada)**<br>[1.8.5](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.5) | **[Descargar EXE](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5/Mirract-Setup-v1.8.5-x64.exe)**<br>194.1 MiB | **[Descargar ZIP](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5/Mirract-v1.8.5-win-x64.zip)**<br>304.0 MiB | [SHA-256](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5/SHA256SUMS.txt) | [Notas de la versión](docs/releases/v1.8.5.md) |
| **Preliminar**<br>[1.8.6-pre3](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.6-pre3) | **[Descargar EXE](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6-pre3/Mirract-Setup-v1.8.6-pre3-x64.exe)**<br>194.4 MiB | **[Descargar ZIP](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6-pre3/Mirract-v1.8.6-pre3-win-x64.zip)**<br>304.5 MiB | [SHA-256](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6-pre3/SHA256SUMS.txt) | [Notas de la versión](docs/releases/v1.8.6-pre3.md) |

- **Primera instalación** — Elige el EXE estable. Si prefieres la versión portátil, extrae todo el ZIP y ejecuta `iPhoneMirror.exe`.
- **Versión preliminar** — Reduce el parpadeo del texto estático con RIFE y mejora la recuperación de la conexión USB tras una cancelación.
- **[Actualización](docs/en/USER_GUIDE.md#install-update-and-uninstall)** — Mantén el mismo tipo de paquete para conservar tus ajustes y perfiles de dispositivo.

[Todas las versiones](https://github.com/RayrenSX/iPhoneMirror/releases) · [Registro de cambios](CHANGELOG.md)

> Windows puede mostrar una advertencia de SmartScreen o de editor desconocido porque los paquetes no tienen una firma de código comercial. Las actualizaciones de iOS pueden afectar la compatibilidad con USB y AirPlay. Consulta las notas de tu versión.

## Inicio rápido

Los siguientes pasos corresponden a [Mirract 1.8.5](docs/releases/v1.8.5.md).

### Primer inicio: completa el asistente de configuración

Al iniciar Mirract por primera vez, elige **Español** y el método de conexión en el asistente. Sigue las indicaciones para comprobar los drivers, vincular el dispositivo y guardar los ajustes de pantalla. Configura el método de control que vayas a usar.

Si omites algún paso, detén la duplicación y el control antes de volver a abrir el asistente en **Ajustes → Aplicación → Configuración inicial · Volver a ejecutar**. [Guía de configuración](docs/en/USER_GUIDE.md#first-launch-and-setup)

Después de la configuración, usa uno de los métodos de conexión siguientes.

### Conectar por USB

1. Abre Mirract, conecta tu iPhone / iPad por USB, desbloquéalo y toca **Confiar** cuando te pregunte si confías en la computadora.
2. Si el asistente no preparó los drivers, abre **Drivers** en la barra lateral izquierda e instala los drivers necesarios y el soporte USB de Apple siguiendo las indicaciones.
3. Selecciona el dispositivo en **Fuentes** y haz clic en **Iniciar duplicación**.

Usa el administrador de drivers incluido para instalar, reparar y quitar drivers. **No reemplaces con Zadig el driver del dispositivo principal de Apple.** Si necesitas ayuda, consulta la [guía de drivers y conexión](docs/en/USER_GUIDE.md#install-and-manage-usb-drivers).

### Conectar por AirPlay

1. Conecta la computadora y el iPhone / iPad a la misma red local y deja Mirract abierto.
2. Abre **Duplicar pantalla** en el Centro de control del iPhone o iPad y selecciona el receptor configurado. Su nombre predeterminado es `Mirract AirPlay`.

Cambia el nombre del receptor y la calidad en **Ajustes → Duplicación → AirPlay inalámbrico**. ¿No aparece el receptor o la pantalla se ve negra? Consulta la [configuración inalámbrica y del firewall](docs/en/USER_GUIDE.md#wireless-airplay).

## Métodos de control y requisitos

La duplicación y el control se configuran por separado. **Que la duplicación funcione no garantiza que el control sea compatible. El requisito de la versión 17.4 indicado abajo se aplica al control táctil por USB / inalámbrico, no a la duplicación normal por USB / AirPlay.**

### Control táctil por USB / inalámbrico

- **Requiere iOS / iPadOS 17.4 o posterior.** También se necesitan el Modo de desarrollador, una imagen de disco de desarrollador (DDI) compatible y que se valide correctamente el servicio HID del dispositivo. La versión del sistema por sí sola no garantiza la compatibilidad con todos los dispositivos.
- **Control por cable (USB)**: Conecta el cable, desbloquea el dispositivo, toca **Confiar** y sigue las indicaciones de preparación de la aplicación.
- **Control inalámbrico**: Empareja el dispositivo y mantenlo accesible en la misma red local. El emparejamiento inicial o la preparación de la DDI pueden requerir una conexión USB. Seleccionar el receptor AirPlay no empareja automáticamente la conexión de control.
- **Mapeo de teclado**: Solo está disponible con estos dos métodos de control táctil; el modo Bluetooth no lo admite. [Configuración y limitaciones](docs/en/USER_GUIDE.md#usb-and-wi-fi-touch-control) · [Mapeo de teclado](docs/en/USER_GUIDE.md#key-mapping)

### Control por Bluetooth

- **Computadora**: Windows 10 1809 o posterior, con un adaptador Bluetooth y un driver que admitan el modo periférico BLE. No basta con tener conectividad Bluetooth común.
- En el **iPhone**, activa **Ajustes → Accesibilidad → Tocar → AssistiveTouch**. En el **iPad**, omite este paso. En ambos casos, sigue las instrucciones para completar el emparejamiento HID y vincular el dispositivo.
- **En qué se diferencia**: No depende del requisito de la versión 17.4 anterior, del Modo de desarrollador ni de una DDI; tampoco hace falta instalar otra aplicación en el teléfono ni hacer jailbreak. Ofrece entrada de puntero y teclado, sin multitáctil real ni mapeo de teclado. [Configuración y compatibilidad de Bluetooth](docs/en/USER_GUIDE.md#bluetooth-control)

> **Solo en la versión de desarrollo.** En `main`, el control por cable o inalámbrico con Universal HID permite [usar el método de entrada del PC](docs/en/USER_GUIDE.md#reverse-control) (guía en inglés). Puedes asignar un atajo de teclado o un botón lateral del ratón para cambiar temporalmente.

## Qué puedes hacer

- **Tener el teléfono en tu escritorio**: Reproduce el audio del sistema y organiza ventanas independientes con pantalla completa, opción de mantenerlas siempre visibles, opacidad y esquinas de pantalla propias de cada dispositivo.
- **Ver varios dispositivos a la vez**: Cada dispositivo tiene su propia sesión y ventana. Las demás sesiones pueden seguir activas cuando cambias la vista previa principal.
- **Usar tu mouse y teclado**: Control por Bluetooth y por USB / inalámbrico con atajos; el control táctil por USB / inalámbrico también admite mapeo de teclado. Revisa los [requisitos de control](#métodos-de-control-y-requisitos) antes de configurarlo.
- **Crear demostraciones, grabaciones y transmisiones**: Haz capturas de pantalla, graba o transmite por RTMP / SRT / WHIP. Usa una ventana independiente limpia en OBS o una cámara virtual en Windows 11. [Guía de salida](docs/en/USER_GUIDE.md#recording-streaming-and-obs)
- **Administrar dispositivos y automatizar tareas**: Explora aplicaciones y archivos, usa herramientas de desarrollo o conecta scripts mediante la API HTTP local, el SDK de Python y MCP. [Administración de dispositivos](docs/en/USER_GUIDE.md#device-management) · [Automatización](sdk/python/README.md)

## Guías y ayuda

Puedes consultar la guía de uso en [inglés](docs/en/USER_GUIDE.md) o en [chino simplificado](docs/USER_GUIDE.md). Los enlaces de la tabla llevan a la documentación en inglés.

| Lo que quieres hacer | Empieza aquí |
|---|---|
| Intercambiar archivos, copiar texto de la pantalla o ejecutar un flujo | [Transferencia de archivos](docs/en/USER_GUIDE.md#choose-a-file-transfer-method) · [Capturas de pantalla y OCR](docs/en/USER_GUIDE.md#screenshots-and-screen-text) · [Flujos](docs/en/USER_GUIDE.md#create-your-first-workflow) |
| Conocer el uso, los requisitos y las soluciones comunes | [Guía de uso](docs/en/USER_GUIDE.md) |
| Configurar teclas, grabación, transmisión u OBS | [Mapeo de teclado](docs/en/USER_GUIDE.md#key-mapping) · [Salida multimedia](docs/en/USER_GUIDE.md#recording-streaming-and-obs) |
| Conectarte a la API local o consultar la documentación técnica | [API HTTP](docs/api/README.md) · [Índice de documentación](docs/en/README.md) |
| Resolver problemas de conexión, video o control | [Preguntas frecuentes](docs/en/USER_GUIDE.md#troubleshooting) · [Guía de soporte](SUPPORT.md) |

## Compilar desde el código fuente

Prepara un entorno de desarrollo en **Windows 10 / 11 x64**:

- Visual Studio 2026 Build Tools con los componentes de desarrollo de escritorio en C++: MSVC, Windows SDK y CMake 3.25 o posterior.
- El SDK de .NET 10 indicado en [`global.json`](global.json) y Python 3.13 x64 para empaquetar el puente de control.
- MSYS2 UCRT64 con GStreamer, libplist, OpenSSL y las dependencias relacionadas para el componente opcional UxPlay, que se compila de forma predeterminada. Consulta la lista de paquetes en el [flujo de trabajo de Windows](.github/workflows/windows-build.yml). La restauración inicial de dependencias requiere acceso a Internet.

Ejecuta en PowerShell:

```powershell
git clone https://github.com/RayrenSX/iPhoneMirror.git
cd iPhoneMirror
./build.ps1 -Configuration Release
```

El script predeterminado compila el núcleo nativo y la aplicación WPF, empaqueta el puente de Python, ejecuta las pruebas y publica una aplicación autocontenida. El punto de entrada habitual es `outputs/iPhoneMirror/iPhoneMirror.exe`; conserva completo el directorio de salida.

Para compilar en Debug y ejecutar las pruebas sin publicar una aplicación autocontenida:

```powershell
./build.ps1 -Configuration Debug -NoPublish
```

`-NoPublish` también prepara las dependencias nativas y el puente. Las pruebas locales de ejecución de WPF requieren un escritorio interactivo. Consulta la [guía de desarrollo y pruebas](docs/en/DEVELOPMENT.md) para conocer los parámetros, el empaquetado del instalador y las validaciones específicas.

## Arquitectura

La aplicación WPF administra los dispositivos, las sesiones y la interfaz. El núcleo en C++ procesa el audio y el video, mientras que una ruta de entrada independiente envía el control de vuelta al dispositivo. El administrador de drivers, un programa independiente, se encarga de los cambios en los drivers.

```mermaid
flowchart LR
    Device["iPhone / iPad"] -->|USB| Core["Núcleo multimedia en C++"]
    Device -->|AirPlay| Wireless["WirelessHost / UxPlayHost"]
    Wireless --> Core
    Core --> Output["Vista previa / audio / grabación y transmisión"]
    App["Aplicación WPF"] -->|Sesiones y ajustes| Core
    App -->|Entrada de mouse y teclado| Control["BLE HID / iUsbBridge"]
    Control --> Device
```

| Módulo | Responsabilidad |
|---|---|
| `src/App` | Interfaz .NET / WPF, sesiones de dispositivos, enrutamiento de entrada, API de automatización y actualizaciones |
| `src/Core` | Núcleo en C++20, USB / QuickTime, decodificación, renderizado con D3D11 y audio WASAPI |
| `src/WirelessHost` / `src/UxPlayHost` | Recepción de AirPlay / DLNA y adaptador alternativo UxPlay, conectados al núcleo mediante IPC |
| `tools/usb_touch_bridge.py` / `tools/iostouch` | Control CoreDevice en Python, preparación de la DDI y administración de dispositivos, empaquetados como `iUsbBridge.exe` |
| `src/DriverInstaller` / `src/VirtualCamera` | Administrador de drivers independiente y componentes de cámara virtual para Windows 11 |
| `src/Shared` / `src/SharedUI` / `sdk/python` | Lógica y componentes de interfaz compartidos, además del SDK de Python / MCP |

Consulta la [guía de arquitectura](docs/en/ARCHITECTURE.md) para conocer los protocolos, la comunicación entre procesos y el flujo de datos detallado.

## Participa

Informa de errores y sugiere funciones en [GitHub Issues](https://github.com/RayrenSX/iPhoneMirror/issues), o únete al **grupo de QQ 1050045279** para hablar sobre la aplicación. Incluye la versión de la aplicación, las versiones de Windows / iOS, el tipo de conexión y los pasos para reproducir el problema. Oculta los identificadores de dispositivos y la información personal en los registros.

Puedes empezar a contribuir con documentación, traducciones, informes de compatibilidad de dispositivos o la corrección de un error concreto. Lee la [guía de contribución](CONTRIBUTING.md) antes de enviar código. Consulta [desarrollo y pruebas](docs/en/DEVELOPMENT.md) para el entorno de compilación y la validación, y [arquitectura](docs/en/ARCHITECTURE.md) para los módulos.

Informa de las vulnerabilidades de seguridad [de forma privada](https://github.com/RayrenSX/iPhoneMirror/security/advisories/new).

## Apoya el desarrollo

Mirract es gratuito y de código abierto. Las donaciones son opcionales y apoyan el desarrollo y el mantenimiento; todas las funciones seguirán siendo gratuitas.

[PayPal](docs/en/DONATE.md#paypal) · [WeChat Pay y Alipay](docs/en/DONATE.md#wechat-pay-and-alipay)

También se agradecen las estrellas, los comentarios y las contribuciones.

## Adaptaciones de la comunidad

Gracias a los desarrolladores que llevan Mirract a más plataformas. Estas adaptaciones se mantienen de forma independiente; consulta en cada proyecto las funciones, las descargas y la compatibilidad.

| Plataforma | Responsable | Proyecto |
|---|---|---|
| Linux | [@furruka](https://github.com/furruka) | [Repositorio](https://github.com/furruka/iPhoneMirror) · [Notas de la adaptación](https://github.com/furruka/iPhoneMirror/blob/linux-port/docs/LINUX_PORT.md) |
| HarmonyOS (PC) | [@zhangziqizZ](https://github.com/zhangziqizZ) / Bilibili @Fantasy_zzq | [Repositorio](https://github.com/zhangziqizZ/iPhoneMirror) · [Notas de la adaptación](https://github.com/zhangziqizZ/iPhoneMirror/blob/main/docs/移植说明.md) |

## Licencia y agradecimientos

El código original de Mirract se publica bajo la licencia [GPL-3.0-only](LICENSE). Para distribuir versiones modificadas hay que cumplir las obligaciones de la GPLv3 sobre el código fuente, los avisos y la distribución bajo la misma licencia. Los componentes de terceros conservan sus propias licencias; consulta los [avisos de terceros](THIRD_PARTY_NOTICES.md).

Gracias a [danielpaulus/quicktime_video_hack](https://github.com/danielpaulus/quicktime_video_hack) y [chotgpt/quicktime_video_hack_windows](https://github.com/chotgpt/quicktime_video_hack_windows) por las referencias para la investigación del protocolo.

Apple, iPhone, iOS y QuickTime son marcas comerciales de Apple Inc. Este proyecto no está afiliado a Apple Inc. ni cuenta con su patrocinio o respaldo.
