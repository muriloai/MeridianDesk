# Sistema Visual e Marca

*[English](../DESIGN.md) · Português (Brasil) · [Índice da Documentação](README.md)*

Todos os estilos WPF e tokens de cor compartilhados ficam centralizados em `src/MeridianDesk.App/Resources/Theme.xaml`, para que novas telas reaproveitem esses papéis visuais e sobrescrevam apenas o que for específico.

## Como os estilos estão organizados

```mermaid
flowchart TB
    Theme["Resources/Theme.xaml"] --> Typo["Tipografia\nAppFontFamily (Segoe UI Variable Text)\nPageTitle · SectionTitle · CardTitle · FormLabel"]
    Theme --> Surface["Superfícies\nSurfaceBorderStyle\nCardCornerRadius (10) · WorkspacePadding"]
    Theme --> Controls["Controles\nButtonBaseStyle · InputBaseStyle\nControlCornerRadius (7)"]
    Theme --> Nav["Menu Lateral Escuro (#17243B)\nNavButtonStyle · SidebarAuditButtonStyle\nSidebarUtilityButtonStyle"]
```

## Tokens de cor e dimensões da janela

![Tokens do sistema visual do Meridian Desk](../images/design-system-board.png)

| Papel | Valor | Onde é usado |
| :--- | :--- | :--- |
| **Azul da Marca (`PrimaryColor`)** | `#2F62D3` | Botões primários e destaque de seleção ativa. |
| **Menu Lateral (`SidebarColor`)** | `#17243B` | Navegação esquerda com seleção clara (`#E7EEFB`), **Bloquear** (`Ctrl+Shift+L`) junto à marca e **Sincronização e Auditoria** fixa no rodapé. |
| **Fundo e Cartões** | `#F7F8FC` / `#FFFFFF` | Área principal e cartões com borda sutil (`#E2E7F0`). |
| **Estados Semânticos** | `#18745B` · `#B45309` · `#DC2626` | Exclusivamente sucesso, atenção/pendência e erro/conflito. |
| **Tamanho da Janela** | `1340 × 860` (mín. `1040 × 680`) | Listas longas e menu lateral permanecem roláveis mesmo na altura mínima. |

## Ativos da marca

A marca vetorial oficial fica em `src/MeridianDesk.App/Assets/meridian.svg`, desenhada com paths vetoriais puros e sem dependência de fontes instaladas. O arquivo `Resources/Brand.xaml` expõe o recurso `MeridianBrandEmblem` para uso na interface, enquanto `Assets/meridian.ico` (16 a 256 px) atende ao executável, à janela principal e à bandeja do sistema.

## Checklist de verificação visual

1. Execute `dotnet test MeridianDesk.slnx`.
2. Valide os módulos na janela padrão (`1340 × 860`) e na janela mínima (`1040 × 680`), usando um cofre de teste separado com dados fictícios.
3. Confira a tela pré-login, os modais, o foco de teclado, os botões desabilitados e a rolagem.
