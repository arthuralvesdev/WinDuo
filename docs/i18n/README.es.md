<div align="center">

# WinDuo

**Un PC gaming. Varios escritorios de Windows independientes. Un cliente Moonlight para cada uno.**

[![CI](https://github.com/arthuralvesdev/WinDuo/actions/workflows/ci.yml/badge.svg)](https://github.com/arthuralvesdev/WinDuo/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](../../LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4.svg)](../../global.json)
![Status: early development](https://img.shields.io/badge/status-early%20development-orange.svg)

[English](../../README.md) · [Português](README.pt-BR.md) · **Español** · [简体中文](README.zh-CN.md)

</div>

> [!WARNING]
> **WinDuo todavía no está listo para jugar.** El código de orquestación está escrito y tiene pruebas automáticas, pero aún no se ha iniciado ninguna sesión con streaming en un PC real con Windows 11. La primera prueba completa se sigue en [#10](https://github.com/arthuralvesdev/WinDuo/issues/10).

## Qué es

El objetivo de WinDuo es que dos o más personas jueguen a la vez en el mismo PC con Windows 11. Cada persona recibe una cuenta y un escritorio de Windows separados, transmitidos a un televisor, portátil, móvil o consola portátil mediante [Moonlight](https://moonlight-stream.org). El usuario principal sigue usando el PC con normalidad.

No hay máquina virtual ni partición de la GPU: las sesiones comparten la misma instalación de Windows y la misma tarjeta gráfica. WinDuo coordina herramientas de código abierto existentes, cada una en su propio proceso.

## Cómo funciona

```mermaid
flowchart LR
    CLI["CLI winduo"] -->|named pipe| SVC["Servicio WinDuo"]
    SVC -->|abre| RDP["SlimFreeRDP"]
    RDP -->|RDP local, habilitado por TermWrap| SES["Sesión de Windows<br/>winduo-seat1"]
    SVC -->|inicia dentro de la sesión| SUN["Sunshine"]
    SES -->|pantalla y audio| SUN
    SUN -->|vídeo| ML["Cliente Moonlight"]
```

| Herramienta | Función | Licencia |
|---|---|---|
| [TermWrap](https://github.com/llccd/TermWrap) | Permite sesiones RDP simultáneas en las ediciones de escritorio de Windows | MIT |
| [SlimFreeRDP](https://github.com/OpenstreamCo/SlimFreeRDP) | Mantiene activa cada sesión sin abrir una ventana | Apache-2.0 |
| [Sunshine](https://github.com/SunshineStream/Sunshine) | Captura, codifica y transmite cada escritorio | GPL-3.0 |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) | Mandos virtuales (previsto) | MIT |

Estas herramientas se instalan por separado. WinDuo no las incluye ni las modifica.

## Estado actual

| Área | Estado |
|---|---|
| Perfiles, puertos y configuración | Probado en Linux |
| Comunicación entre la CLI y el servicio | Probado en Linux |
| Iniciar, detener y revertir sesiones | Escrito, a la espera de Windows 11 |
| Diagnóstico `winduo doctor` | Parcial: faltan las comprobaciones de GPU, pantalla y audio ([#2](https://github.com/arthuralvesdev/WinDuo/issues/2)) |
| Watchdog que reinicia sesiones con fallos | Lógica probada con simulaciones; falta la telemetría de la GPU ([#3](https://github.com/arthuralvesdev/WinDuo/issues/3)) |
| Instalación asistida de TermWrap | Previsto ([#15](https://github.com/arthuralvesdev/WinDuo/issues/15)) |
| Audio aislado por sesión | Previsto ([#6](https://github.com/arthuralvesdev/WinDuo/issues/6)) |
| Un mando por sesión | Previsto ([#7](https://github.com/arthuralvesdev/WinDuo/issues/7)) |
| Dos clientes de Steam a la vez | Previsto ([#8](https://github.com/arthuralvesdev/WinDuo/issues/8)) |
| Gestor gráfico | Previsto ([#13](https://github.com/arthuralvesdev/WinDuo/issues/13)) |

[docs/STATUS.md](../STATUS.md) enumera cada función y cómo se ha probado.

## Pruébalo

Necesitas [Git](https://git-scm.com) y el [SDK de .NET 11](https://dotnet.microsoft.com/download). La compilación, las pruebas y el diagnóstico general funcionan en Windows y Linux:

```bash
git clone https://github.com/arthuralvesdev/WinDuo.git
cd WinDuo
dotnet build WinDuo.slnx
dotnet test WinDuo.slnx
dotnet run --project src/WinDuo.Cli -- doctor
```

Para ayudar a probar una sesión real, usa un PC con Windows 11 en el que puedas permitirte resolver problemas. Sigue la [guía de instalación](../windows/SETUP-AND-BUILD.md) y después la [guía de la primera sesión](../windows/POC-SINGLE-SESSION.md).

## Comandos

| Comando | Qué hace |
|---|---|
| `winduo config init` | Crea la configuración con un perfil predeterminado a 1080p60, `winduo-seat1` |
| `winduo config add-profile <nombre>` | Añade un perfil; los nombres empiezan por `winduo-` |
| `winduo doctor` | Comprueba el PC y explica qué falta |
| `winduo start <nombre>` / `stop <nombre>` | Inicia o detiene una sesión |
| `winduo list` / `status <nombre>` | Muestra las sesiones y su estado |
| `winduo recover <nombre>` | Reinicia una sesión que ha fallado |
| `winduo logs [nombre]` | Muestra los eventos recientes |

`start`, `stop`, `list`, `status`, `recover` y `logs` necesitan el servicio de WinDuo, que solo se ejecuta en Windows.

## Límites y seguridad

- **Anti-cheat:** algunos juegos pueden negarse a funcionar en una sesión remota o secundaria. WinDuo solo avisa si encuentra un anti-cheat y nunca intenta eludirlo.
- **Protecciones de Windows:** WinDuo no desactiva UAC, no carga controladores sin firmar ni modifica `termsrv.dll` en el disco. TermWrap cambia en memoria el comportamiento del servicio de Escritorio remoto, y la decisión de instalarlo es tuya.
- **Licencia de Windows:** los términos de Microsoft pueden restringir las sesiones simultáneas en Windows Home y Pro. Consulta los términos que se te aplican.
- **Rendimiento:** todas las sesiones comparten procesador, GPU, memoria y codificador de vídeo.

## Documentación

[Arquitectura](../ARCHITECTURE.md) ·
[Hoja de ruta](../ROADMAP.md) ·
[Investigación](../RESEARCH.md) ·
[Lista de validación en Windows](../windows/VALIDATION-CHECKLIST.md) ·
[Seguridad](../../SECURITY.md)

La documentación técnica está en inglés.

## Cómo contribuir

Lo que más ayuda ahora es probar en Windows 11: busca las issues con la etiqueta [`precisa-windows`](https://github.com/arthuralvesdev/WinDuo/labels/precisa-windows) («necesita Windows»). Las issues están en portugués, pero también puedes escribir en inglés. Lee antes [CONTRIBUTING.md](../../CONTRIBUTING.md).

## Licencia

[MIT](../../LICENSE). Las herramientas de terceros conservan sus propias licencias; consulta [THIRD_PARTY_NOTICES.md](../../THIRD_PARTY_NOTICES.md).
