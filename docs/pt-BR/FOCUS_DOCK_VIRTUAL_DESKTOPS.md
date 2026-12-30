# Dock de Foco em Áreas Virtuais do Windows 11

*[English](../FOCUS_DOCK_VIRTUAL_DESKTOPS.md) · Português (Brasil) · [Dock de Foco e Controle de Tempo](FOCUS_DOCK.md) · [Índice da Documentação](README.md)*

A API pública `IVirtualDesktopManager` do Windows não oferece um método para fixar apenas uma janela em todas as áreas virtuais. Por isso, para manter o Dock de Foco visível sem arrastar a janela principal junto, o `VirtualDesktopWindowScope` usa interfaces COM internas do Shell (`IApplicationViewCollection` e `IVirtualDesktopPinnedApps`) aplicadas exclusivamente à janela `FocusDockWindow`.

## Como a fixação é aplicada e verificada

![Dock de Foco nas áreas virtuais do Windows 11](../images/focus-dock-desktops.png)

```mermaid
flowchart LR
    Dock["FocusDockWindow\n(Topmost · Sem borda · Sem Taskbar)"] --> Delay["Aguarda Loaded + 1s\n(Shell registra o HWND)"]
    Delay --> Scope["VirtualDesktopWindowScope\nPin / Unpin via Shell COM"]
    Scope --> Check{"Windows confirma\nIsViewPinned?"}
    Check -->|Sim| OK["Aplicado só na janela do Dock"]
    Check -->|Não| Warn["Exibe aviso de erro no Dock\n(Sem falha silenciosa)"]
```

Esse comportamento foi validado no Windows 11 26H2 (build `26300.10075`), mas como interfaces internas do Shell podem mudar entre versões do sistema, vale repetir o roteiro visual abaixo após grandes atualizações do Windows.

## Roteiro de validação visual

1. Desbloqueie um cofre e abra o dock em **Configurações → Abrir dock** ou pelo menu da bandeja.
2. Crie **3 áreas virtuais** (`Win + Tab`), mantenha **Mostrar o dock em todas as áreas de trabalho** ativado, percorra as três (`Win + Ctrl + ← / →`) e confirme que a mesma janela acompanha todas.
3. Desative a opção na bandeja ou em Configurações, troque de área para verificar que o dock ficou restrito à área de origem e reative em seguida.
4. Confirme que o dock **não aparece** na barra de tarefas nem no `Alt + Tab`.
5. Feche, reabra e reinicie o aplicativo para garantir que a preferência ficou salva e que não surgiram janelas duplicadas.

Se uma atualização futura do Windows quebrar essa integração, basta desativar a opção em Configurações até que as definições das interfaces COM sejam atualizadas.

## Referências técnicas

- [Microsoft Learn: `IVirtualDesktopManager`](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ivirtualdesktopmanager)
- [Implementação de referência: `VirtualDesktop11-24H2.cs`](https://github.com/MScholtes/VirtualDesktop/blob/master/VirtualDesktop11-24H2.cs)
