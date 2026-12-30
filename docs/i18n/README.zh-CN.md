<div align="center">

# WinDuo

**一台游戏电脑，多个独立的 Windows 桌面，每个桌面对应一个 Moonlight 客户端。**

[![CI](https://github.com/arthuralvesdev/WinDuo/actions/workflows/ci.yml/badge.svg)](https://github.com/arthuralvesdev/WinDuo/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](../../LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4.svg)](../../global.json)
![Status: early development](https://img.shields.io/badge/status-early%20development-orange.svg)

[English](../../README.md) · [Português](README.pt-BR.md) · [Español](README.es.md) · **简体中文**

</div>

> [!WARNING]
> **WinDuo 目前还不能用于游戏。** 编排代码已经写好并有自动化测试，但尚未在真实的 Windows 11 电脑上启动过任何串流会话。首次端到端测试的进展见 [#10](https://github.com/arthuralvesdev/WinDuo/issues/10)。

## 项目简介

WinDuo 的目标是让两个或更多人同时在同一台 Windows 11 电脑上玩游戏。每个人都有独立的 Windows 账户和桌面，并通过 [Moonlight](https://moonlight-stream.org) 串流到电视、笔记本、手机或掌机。主用户可以照常使用电脑。

WinDuo 不使用虚拟机，也不划分 GPU：所有会话共用同一个 Windows 系统和同一块显卡。它负责协调现有的开源工具，每个工具都在各自的进程中运行。

## 工作原理

```mermaid
flowchart LR
    CLI["winduo 命令行"] -->|named pipe| SVC["WinDuo 服务"]
    SVC -->|打开| RDP["SlimFreeRDP"]
    RDP -->|本地 RDP（由 TermWrap 启用）| SES["Windows 会话<br/>winduo-seat1"]
    SVC -->|在会话内启动| SUN["Sunshine"]
    SES -->|画面和声音| SUN
    SUN -->|视频流| ML["Moonlight 客户端"]
```

| 工具 | 作用 | 许可证 |
|---|---|---|
| [TermWrap](https://github.com/llccd/TermWrap) | 允许 Windows 桌面版同时运行多个 RDP 会话 | MIT |
| [SlimFreeRDP](https://github.com/OpenstreamCo/SlimFreeRDP) | 在不显示窗口的情况下保持会话运行 | Apache-2.0 |
| [Sunshine](https://github.com/SunshineStream/Sunshine) | 采集、编码并串流每个桌面 | GPL-3.0 |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) | 虚拟手柄（计划中） | MIT |

这些工具需要单独安装。WinDuo 不附带也不修改它们。

## 当前状态

| 功能 | 状态 |
|---|---|
| 配置档、端口分配和配置文件 | 已在 Linux 上测试 |
| 命令行与服务之间的通信 | 已在 Linux 上测试 |
| 会话的启动、停止和回滚 | 已编写，等待 Windows 11 验证 |
| `winduo doctor` 诊断 | 部分完成：缺少 GPU、显示和音频检测（[#2](https://github.com/arthuralvesdev/WinDuo/issues/2)） |
| 自动重启故障会话的看门狗 | 逻辑已通过模拟测试；缺少 GPU 遥测（[#3](https://github.com/arthuralvesdev/WinDuo/issues/3)） |
| TermWrap 辅助安装 | 计划中（[#15](https://github.com/arthuralvesdev/WinDuo/issues/15)） |
| 各会话音频隔离 | 计划中（[#6](https://github.com/arthuralvesdev/WinDuo/issues/6)） |
| 每个会话独立手柄 | 计划中（[#7](https://github.com/arthuralvesdev/WinDuo/issues/7)） |
| 同时运行两个 Steam 客户端 | 计划中（[#8](https://github.com/arthuralvesdev/WinDuo/issues/8)） |
| 图形管理界面 | 计划中（[#13](https://github.com/arthuralvesdev/WinDuo/issues/13)） |

[docs/STATUS.md](../STATUS.md) 列出了每项功能及其测试方式。

## 试一试

需要 [Git](https://git-scm.com) 和 [.NET 11 SDK](https://dotnet.microsoft.com/download)。编译、测试和通用诊断可在 Windows 和 Linux 上运行：

```bash
git clone https://github.com/arthuralvesdev/WinDuo.git
cd WinDuo
dotnet build WinDuo.slnx
dotnet test WinDuo.slnx
dotnet run --project src/WinDuo.Cli -- doctor
```

如果想帮助测试真实会话，请使用一台出现问题也不影响日常使用的 Windows 11 电脑，先按照[安装指南](../windows/SETUP-AND-BUILD.md)操作，再阅读[单会话指南](../windows/POC-SINGLE-SESSION.md)。

## 命令

| 命令 | 作用 |
|---|---|
| `winduo config init` | 创建配置，其中包含默认的 1080p60 配置档 `winduo-seat1` |
| `winduo config add-profile <名称>` | 添加配置档；名称必须以 `winduo-` 开头 |
| `winduo doctor` | 检查电脑并说明缺少什么 |
| `winduo start <名称>` / `stop <名称>` | 启动或停止会话 |
| `winduo list` / `status <名称>` | 显示会话及其状态 |
| `winduo recover <名称>` | 重启发生故障的会话 |
| `winduo logs [名称]` | 显示最近的事件 |

`start`、`stop`、`list`、`status`、`recover` 和 `logs` 需要 WinDuo 服务，该服务只能在 Windows 上运行。

## 限制与安全

- **反作弊：** 有些游戏可能拒绝在远程会话或第二个会话中运行。WinDuo 只会提示检测到的反作弊软件，绝不会尝试绕过。
- **Windows 保护机制：** WinDuo 不会关闭 UAC、加载未签名的驱动程序，也不会修改磁盘上的 `termsrv.dll`。TermWrap 会在内存中改变远程桌面服务的行为，是否安装由你决定。
- **Windows 许可：** Microsoft 的许可条款可能限制在 Windows 家庭版和专业版上同时使用多个会话。请查看适用于你的条款。
- **性能：** 所有会话共用同一套 CPU、GPU、内存和视频编码器。

## 文档

[架构](../ARCHITECTURE.md) ·
[路线图](../ROADMAP.md) ·
[调研](../RESEARCH.md) ·
[Windows 验证清单](../windows/VALIDATION-CHECKLIST.md) ·
[安全](../../SECURITY.md)

技术文档为英文。

## 参与贡献

目前最需要的是在 Windows 11 上进行测试：请查看带有 [`precisa-windows`](https://github.com/arthuralvesdev/WinDuo/labels/precisa-windows)（“需要 Windows”）标签的 issue。现有 issue 以葡萄牙语撰写，也欢迎使用英语。参与前请先阅读 [CONTRIBUTING.md](../../CONTRIBUTING.md)。

## 许可证

[MIT](../../LICENSE)。第三方工具保留各自的许可证，详见 [THIRD_PARTY_NOTICES.md](../../THIRD_PARTY_NOTICES.md)。
