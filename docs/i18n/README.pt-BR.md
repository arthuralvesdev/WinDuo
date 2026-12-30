<div align="center">

# WinDuo

**Um PC gamer. Vários desktops Windows independentes. Um cliente Moonlight para cada um.**

[![CI](https://github.com/arthuralvesdev/WinDuo/actions/workflows/ci.yml/badge.svg)](https://github.com/arthuralvesdev/WinDuo/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](../../LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4.svg)](../../global.json)
![Status: early development](https://img.shields.io/badge/status-early%20development-orange.svg)

[English](../../README.md) · **Português** · [Español](README.es.md) · [简体中文](README.zh-CN.md)

</div>

> [!WARNING]
> **O WinDuo ainda não está pronto para jogar.** O código de orquestração está escrito e tem testes automáticos, mas nenhuma sessão com streaming foi iniciada em um PC real com Windows 11. O primeiro teste completo está na [#10](https://github.com/arthuralvesdev/WinDuo/issues/10).

## O que é

O objetivo do WinDuo é permitir que duas ou mais pessoas joguem ao mesmo tempo no mesmo PC com Windows 11. Cada pessoa recebe uma conta e um desktop do Windows separados, transmitidos para uma TV, notebook, celular ou portátil pelo [Moonlight](https://moonlight-stream.org). O usuário principal continua usando o PC normalmente.

Não há máquina virtual nem divisão da GPU: as sessões compartilham a mesma instalação do Windows e a mesma placa de vídeo. O WinDuo coordena ferramentas de código aberto que já existem, cada uma em seu próprio processo.

## Como funciona

```mermaid
flowchart LR
    CLI["CLI winduo"] -->|named pipe| SVC["Serviço WinDuo"]
    SVC -->|abre| RDP["SlimFreeRDP"]
    RDP -->|RDP local, liberado pelo TermWrap| SES["Sessão do Windows<br/>winduo-seat1"]
    SVC -->|inicia dentro da sessão| SUN["Sunshine"]
    SES -->|tela e áudio| SUN
    SUN -->|vídeo| ML["Cliente Moonlight"]
```

| Ferramenta | Função | Licença |
|---|---|---|
| [TermWrap](https://github.com/llccd/TermWrap) | Permite sessões RDP simultâneas nas edições de desktop do Windows | MIT |
| [SlimFreeRDP](https://github.com/OpenstreamCo/SlimFreeRDP) | Mantém cada sessão ativa sem abrir janela | Apache-2.0 |
| [Sunshine](https://github.com/SunshineStream/Sunshine) | Captura, codifica e transmite cada desktop | GPL-3.0 |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) | Controles virtuais (planejado) | MIT |

Você instala essas ferramentas separadamente. O WinDuo não as inclui nem as modifica.

## Estado atual

| Área | Estado |
|---|---|
| Perfis, portas e configuração | Testado no Linux |
| Comunicação entre CLI e serviço | Testado no Linux |
| Iniciar, encerrar e desfazer sessões | Escrito, aguardando Windows 11 |
| Diagnóstico `winduo doctor` | Parcial: faltam as verificações de GPU, tela e áudio ([#2](https://github.com/arthuralvesdev/WinDuo/issues/2)) |
| Watchdog que reinicia sessões com falha | Lógica testada com simulações; falta a telemetria da GPU ([#3](https://github.com/arthuralvesdev/WinDuo/issues/3)) |
| Instalação assistida do TermWrap | Planejado ([#15](https://github.com/arthuralvesdev/WinDuo/issues/15)) |
| Áudio isolado por sessão | Planejado ([#6](https://github.com/arthuralvesdev/WinDuo/issues/6)) |
| Um controle por sessão | Planejado ([#7](https://github.com/arthuralvesdev/WinDuo/issues/7)) |
| Dois clientes Steam lado a lado | Planejado ([#8](https://github.com/arthuralvesdev/WinDuo/issues/8)) |
| Gerenciador gráfico | Planejado ([#13](https://github.com/arthuralvesdev/WinDuo/issues/13)) |

O [docs/STATUS.md](../STATUS.md) lista cada recurso e como ele foi testado.

## Experimente

Você precisa do [Git](https://git-scm.com) e do [SDK do .NET 11](https://dotnet.microsoft.com/download). A compilação, os testes e o diagnóstico geral funcionam no Windows e no Linux:

```bash
git clone https://github.com/arthuralvesdev/WinDuo.git
cd WinDuo
dotnet build WinDuo.slnx
dotnet test WinDuo.slnx
dotnet run --project src/WinDuo.Cli -- doctor
```

Para ajudar a testar uma sessão real, use um PC com Windows 11 em que você possa resolver problemas com calma. Siga o [guia de instalação](../windows/SETUP-AND-BUILD.md) e depois o [guia da primeira sessão](../windows/POC-SINGLE-SESSION.md).

## Comandos

| Comando | O que faz |
|---|---|
| `winduo config init` | Cria a configuração com um perfil padrão em 1080p60, `winduo-seat1` |
| `winduo config add-profile <nome>` | Adiciona um perfil; os nomes começam com `winduo-` |
| `winduo doctor` | Verifica o PC e explica o que falta |
| `winduo start <nome>` / `stop <nome>` | Inicia ou encerra uma sessão |
| `winduo list` / `status <nome>` | Mostra as sessões e o estado delas |
| `winduo recover <nome>` | Reinicia uma sessão que falhou |
| `winduo logs [nome]` | Mostra os eventos recentes |

`start`, `stop`, `list`, `status`, `recover` e `logs` precisam do serviço do WinDuo, que só roda no Windows.

## Limites e segurança

- **Anti-cheat:** alguns jogos podem se recusar a abrir em uma sessão remota ou secundária. O WinDuo apenas avisa quando encontra um anti-cheat e nunca tenta burlá-lo.
- **Proteções do Windows:** o WinDuo não desativa o UAC, não carrega drivers sem assinatura e não altera o `termsrv.dll` em disco. O TermWrap muda o comportamento do serviço de Área de Trabalho Remota na memória, e a decisão de instalá-lo é sua.
- **Licença do Windows:** os termos da Microsoft podem restringir sessões simultâneas no Windows Home e Pro. Confira os termos que se aplicam a você.
- **Desempenho:** todas as sessões dividem o mesmo processador, GPU, memória e codificador de vídeo.

## Documentação

[Arquitetura](../ARCHITECTURE.md) ·
[Roteiro](../ROADMAP.md) ·
[Pesquisa](../RESEARCH.md) ·
[Checklist de validação no Windows](../windows/VALIDATION-CHECKLIST.md) ·
[Segurança](../../SECURITY.md)

A documentação técnica está em inglês.

## Como contribuir

O que mais ajuda agora é testar no Windows 11: procure as issues com a etiqueta [`precisa-windows`](https://github.com/arthuralvesdev/WinDuo/labels/precisa-windows). Leia antes o [CONTRIBUTING.md](../../CONTRIBUTING.md).

## Licença

[MIT](../../LICENSE). As ferramentas de terceiros mantêm as próprias licenças; veja [THIRD_PARTY_NOTICES.md](../../THIRD_PARTY_NOTICES.md).
