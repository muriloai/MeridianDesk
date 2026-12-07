# Meridian Desk

_[English](README.md) · Português (Brasil)_

O Meridian Desk é um organizador pessoal local-first para Windows. Ele reúne contatos, agenda, tarefas com controle de tempo e foco, financeiro, assinaturas e notas em um único arquivo criptografado `.mdvault` na sua máquina, sem servidor intermediário e sem sincronização escondida em segundo plano.

Você pode executar o aplicativo de uma pasta portátil ou pendrive, ou instalá-lo no seu perfil de usuário do Windows.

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

Seus dados ficam em um único arquivo criptografado. A sincronização com o Google só roda quando você dispara manualmente, usando sua própria credencial OAuth Desktop. A importação da Meta lê o `.zip` ou `.json` diretamente em memória no seu computador.

![Arquitetura local-first do Meridian Desk](docs/images/hero-ecosystem.png)

## O que você pode gerenciar

| Área                                 | O que faz                                                                                                                                                                                                                                                                            |
| :----------------------------------- | :----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Cofre `.mdvault`**                 | Desbloqueia por senha ou chave de recuperação de 160 bits, bloqueia por inatividade ou bloqueio do Windows (`Ctrl+Shift+L`), gera backup `.bkp` validado antes de migrar esquema e impede abertura de cofres de versões futuras sem alterar o arquivo.                               |
| **Hoje e Alertas**                   | Consolida aniversários, compromissos, tarefas, vencimentos e renovações em horizontes de 7, 15 ou 30 dias, com notificações na bandeja, banner flutuante e histórico restaurável.                                                                                                    |
| **Agenda e Tarefas**                 | Combina calendário mensal com listas personalizadas, destaque com estrela, prazos, lembretes, recorrência e subtarefas.                                                                                                                                                              |
| **Dock de Foco e Controle de Tempo** | Computa o tempo trabalhado diretamente nas suas tarefas locais ou do Google em uma barra compacta sempre visível (uma tarefa ativa por vez), empilhando interrupções (`A → B → C`), gravando checkpoints a cada 15 segundos e podendo acompanhar todas as áreas virtuais do Windows. |
| **Contatos e Meta**                  | Organiza pessoas e empresas com filtro instantâneo sem acento, link direto para WhatsApp, importação offline de JSON/ZIP da Meta e revisão assistida de duplicados.                                                                                                                  |
| **Financeiro, Assinaturas e Notas**  | Controla compras à vista, parceladas (distribuição exata de centavos) e recorrentes, ciclos de fatura, projeção diária de liquidez, exportação CSV/JSON, renovações e notas por grupo.                                                                                               |
| **Sincronização Google (opcional)**  | Conecta via OAuth 2.0 PKCE com seleção individual de serviços por conta, auditoria campo a campo antes do envio, bloqueio de conflitos estilo Git, transferência entre contas e backup privado cifrado no Drive.                                                                     |

---

## Baixar ou compilar do código-fonte

**Pacote portátil pronto:** baixe o `MeridianDesk-<versao>-win-x64.zip` e o arquivo `.sha256` na aba **Releases**, confira o hash, extraia e execute `MeridianDesk.exe`.

> O Windows Defender SmartScreen pode exibir um aviso na primeira execução porque o executável comunitário não possui assinatura digital comercial. Confira sempre o `.sha256` da release antes de abrir.

**Compilar do código-fonte (Windows 10/11 x64 + .NET 10 SDK):**

```powershell
dotnet build MeridianDesk.slnx
dotnet test MeridianDesk.slnx
```

Para gerar o pacote ZIP autocontido `win-x64` com testes e validação smoke:

```powershell
.\scripts\publish-win-x64.ps1
```

---

## Licença

Código próprio sob a [Licença MIT](LICENSE). Os avisos de terceiros estão em [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) e na tela **Sobre** do aplicativo.

