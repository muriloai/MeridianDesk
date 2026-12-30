# Documentação

*[English](../README.md) · Português (Brasil) · [Voltar ao README](../../README.pt-BR.md)*

Use este índice para acessar os guias de uso, as notas de arquitetura e o fluxo de release manual do Meridian Desk.

```mermaid
flowchart TB
    Root["README.pt-BR.md"] --> Users["Guias de Uso"]
    Root --> Eng["Arquitetura e Operação"]

    Users --> U1["FOCUS_DOCK.md\nFoco e Controle de Tempo em Tarefas"]
    Users --> U2["GOOGLE_CLOUD_OAUTH.md\nOAuth 2.0 e Sync Manual"]
    Users --> U3["META_CONTACTS_IMPORT.md\nImportação Offline JSON/ZIP"]

    Eng --> E1["ARCHITECTURE.md\nCamadas, .mdvault e Fluxos"]
    Eng --> E2["DESIGN.md\nTema WPF e Marca"]
    Eng --> E3["FOCUS_DOCK_VIRTUAL_DESKTOPS.md\nValidação no Windows 11"]
    Eng --> E4["RELEASING.md\nGuia de Release Manual"]
```

## Guias de uso

| Guia | O que você encontra |
| :--- | :--- |
| [Dock de Foco e Controle de Tempo](FOCUS_DOCK.md) | Como registrar o tempo trabalhado em tarefas locais ou do Google (uma por vez), lidar com interrupções sem perder o ponto anterior e recuperar sessões após quedas. |
| [Google Cloud OAuth 2.0](GOOGLE_CLOUD_OAUTH.md) | Como criar sua credencial Desktop App no Google Cloud, conectar contas, gerenciar backups no Drive e resolver conflitos. |
| [Importação de Contatos da Meta](META_CONTACTS_IMPORT.md) | Como exportar conexões do Facebook e do Instagram em JSON/ZIP e revisar duplicatas offline. |

## Engenharia e releases

| Documento | O que cobre |
| :--- | :--- |
| [Arquitetura](ARCHITECTURE.md) | Camadas da solução, formato `.mdvault`, desbloqueio e backup, lotes offline, sincronização manual e mapa de diretórios. |
| [Sistema Visual e Marca](DESIGN.md) | Tokens em `Theme.xaml`, paleta semântica, dimensões da janela e ativos vetoriais da marca. |
| [Dock em Áreas Virtuais](FOCUS_DOCK_VIRTUAL_DESKTOPS.md) | Como `VirtualDesktopWindowScope` fixa apenas a janela do dock e como validar a integração após atualizações do Windows. |
| [Guia de Release Manual](RELEASING.md) | Como atualizar a versão, gerar e validar o pacote `win-x64` localmente e publicar uma Release no GitHub. |
