<h1 align="center">
  <img src="src/MeridianDesk.App/Assets/meridian.svg" width="108" height="108" alt="">
  <br>
  Meridian Desk
</h1>

<p align="center">
  <a href="README.md">English</a> · <strong>Português (Brasil)</strong>
</p>

O Meridian Desk é um organizador pessoal local-first para Windows que reúne contatos, agenda, tarefas com controle de tempo e foco, finanças, assinaturas e notas em um único arquivo criptografado `.mdvault` na sua máquina, sem servidor intermediário e sem sincronização oculta em segundo plano.

Você pode usar o aplicativo diretamente de uma pasta portátil ou pendrive, ou instalá-lo no seu perfil de usuário do Windows.

![Painel Hoje do Meridian Desk](docs/images/meridian-desk-preview.jpg)

---

## Como o Meridian Desk funciona

```mermaid
flowchart LR
    User["Você (Windows 10/11)"] --> App["Meridian Desk\nApp Desktop · Dock de Foco · Bandeja"]
    App --> Vault[("Arquivo único .mdvault\nSQLCipher · Argon2id · AES-256-GCM")]
    App -.->|Sincronização manual| Google["Google Cloud\nContatos · Agenda · Tarefas · Private Vault"]
    App -.->|100% offline| Meta["Exportação Meta\n(.json / .zip)"]
```

Seus dados ficam concentrados em um único arquivo criptografado, enquanto a sincronização com o Google só executa quando você aciona o botão manualmente, usando sua própria credencial OAuth Desktop. Já a importação de contatos da Meta lê o arquivo `.zip` ou `.json` diretamente em memória no seu computador, sem enviar nada para fora.

![Arquitetura local-first do Meridian Desk](docs/images/hero-ecosystem.png)

## O que você pode gerenciar

| Área | O que faz |
| :--- | :--- |
| **Cofre `.mdvault`** | Desbloqueia com senha ou chave de recuperação de 160 bits (com ficha de recuperação verificada), bloqueia por inatividade ou bloqueio do Windows (`Ctrl+Shift+L`), cria backups `.bkp` validados com cópias rotativas de proteção e recusa abrir cofres de versões futuras sem alterar o arquivo original. |
| **Hoje e Alertas** | Reúne aniversários, compromissos, tarefas, vencimentos e renovações em horizontes de 7, 15 ou 30 dias, com notificações na bandeja, banner flutuante e histórico restaurável. |
| **Agenda e Tarefas** | Combina calendário mensal com listas personalizadas, destaque com estrela, prazos, lembretes, recorrência e subtarefas. |
| **Dock de Foco e Controle de Tempo** | Registra o tempo trabalhado diretamente nas suas tarefas locais ou do Google em uma barra compacta sempre visível (uma tarefa ativa por vez), empilhando interrupções (`A → B → C`), salvando checkpoints a cada 15 segundos e podendo acompanhar todas as áreas virtuais do Windows. |
| **Contatos e Meta** | Organiza pessoas e empresas com busca instantânea sem acento, atalho direto para o WhatsApp, importação offline de JSON/ZIP da Meta e revisão guiada de duplicatas. |
| **Finanças, Assinaturas e Notas** | Controla compras à vista, parceladas (com distribuição exata de centavos) e recorrentes, ciclos de fatura, projeção diária de liquidez, renovações, notas por grupo e marcação individual **Só neste cofre**. |
| **Exportação e Importação em Lotes** | Exporta e importa todas as 7 áreas offline em **CSV, Excel (`.xlsx`) e JSON**, com arquivos separados por titular, modelos oficiais em inglês e português, mapeamento manual de colunas, proteção contra fórmulas em planilhas, cópia ou movimentação entre titulares no mesmo cofre e exportação somente leitura de outro cofre. |
| **Sincronização Google (opcional)** | Conecta via OAuth 2.0 PKCE com seleção individual de serviços por conta, auditoria campo a campo antes do envio, bloqueio de conflitos no estilo Git, transferência entre contas, prévia somente leitura no Drive, backups manuais independentes, promoção a ativo e exclusão total verificada no Drive. |

---

## Baixar ou compilar do código-fonte

**Pacote portátil pronto:** baixe o arquivo `MeridianDesk-<versão>-win-x64.zip` e o respectivo `.sha256` na aba **Releases**, confira o hash, extraia o conteúdo e execute `MeridianDesk.exe`.

> O Windows Defender SmartScreen pode exibir um aviso na primeira execução porque o executável comunitário não possui assinatura digital comercial; confira sempre o `.sha256` da release antes de abrir.

**Compilar do código-fonte (Windows 10/11 x64 + .NET 10 SDK):**

```powershell
dotnet build MeridianDesk.slnx
dotnet test MeridianDesk.slnx
```

Para gerar o pacote ZIP independente `win-x64` com testes automatizados e validação smoke:

```powershell
.\scripts\publish-win-x64.ps1
```

---

## Documentação

Consulte o [Índice da Documentação em Português](docs/pt-BR/README.md) ou vá direto ao guia desejado:

- **Guias de Uso:** [Dock de Foco e Controle de Tempo](docs/pt-BR/FOCUS_DOCK.md) · [Google Cloud OAuth](docs/pt-BR/GOOGLE_CLOUD_OAUTH.md) · [Importação da Meta](docs/pt-BR/META_CONTACTS_IMPORT.md)
- **Engenharia:** [Arquitetura](docs/pt-BR/ARCHITECTURE.md) · [Sistema Visual](docs/pt-BR/DESIGN.md) · [Dock em Áreas Virtuais](docs/pt-BR/FOCUS_DOCK_VIRTUAL_DESKTOPS.md) · [Guia de Release Manual](docs/pt-BR/RELEASING.md)
- **Políticas:** [Security (EN)](SECURITY.md) · [Contributing (EN)](CONTRIBUTING.md)

---

## Licença

O código próprio é distribuído sob a [Licença MIT](LICENSE), e os avisos de bibliotecas de terceiros ficam disponíveis em [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) e na tela **Sobre** do aplicativo.
