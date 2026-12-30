# Arquitetura

*[English](../ARCHITECTURE.md) · Português (Brasil) · [Índice da Documentação](README.md)*

O Meridian Desk é um aplicativo desktop para Windows construído em WPF sobre .NET 10, estruturado em Clean Architecture com Ports & Adapters e MVVM para manter as regras de domínio independentes da interface, do banco de dados e de APIs externas.

## Como os projetos se relacionam

```mermaid
flowchart LR
    App["MeridianDesk.App\nWPF · Shell · Features\nViewModels · Bandeja · Dock"]
    Infra["MeridianDesk.Infrastructure\nEF Core · SQLCipher VFS\nVault · DataTransfer · Serviços"]
    Google["MeridianDesk.Integrations.Google\nOAuth PKCE · REST · Private Vault\nTransferências · Compatibility Probe"]
    Core["MeridianDesk.Core\nDomínio · Regras Puras\nVaultCrypto · MdVaultHeader · Ports"]

    App --> Infra
    App --> Google
    App --> Core
    Google --> Infra
    Google --> Core
    Infra --> Core
```

| Projeto | Responsabilidade |
| :--- | :--- |
| `src/MeridianDesk.Core` | Entidades de domínio, cálculos puros (centavos, ciclos de fatura, recorrências e normalização telefônica), política central de disponibilidade (`CategoryAvailabilityPolicy`), `VaultCrypto`, `MdVaultHeader`, recursos `.resx` e portas de integração, sem dependências de WPF ou EF Core. |
| `src/MeridianDesk.Infrastructure` | Persistência SQLCipher + EF Core (`MdVaultVfs`), `VaultSessionService`, `VaultInspector`, `VaultRecordComparisonService`, `AppDeploymentEnvironment`, camada `DataTransfer` (CSV, `.xlsx`, JSON e Copiar/Mover) e serviços de domínio (`Today`, `Alerts`, `Finance`, `Focus`, `Notes`, `People`, `Subscriptions`, `Accounts` e `Sync`). |
| `src/MeridianDesk.Integrations.Google` | Provedor Google conectado via `IAccountProviderIntegration`, reunindo OAuth 2.0 loopback PKCE, sincronização REST, auditoria 3-way de conflitos, transferências entre contas, cofre privado no Drive (com prévia somente leitura, backups manuais independentes, promoção a ativo e exclusão total verificada) e sonda de compatibilidade remota. |
| `src/MeridianDesk.App` | Composition root (`App.xaml.cs`), janelas em `Shell/`, módulos em `Features/`, ViewModels, conversores organizados por domínio, bandeja, monitor de inatividade e worker local de alertas. |
| `tests/MeridianDesk.Core.Tests` | Testes unitários puros em `net10.0`, sem dependência de WPF ou DLL nativa. |
| `tests/MeridianDesk.Tests` | Testes de integração com SQLCipher real, durabilidade WAL, concorrência, portabilidade em 21 combinações, comparação de cofres, foco e ViewModels em `net10.0-windows`. |

## Como o `.mdvault` armazena e protege os dados

Cada cofre fica salvo em um único arquivo (por padrão, `vaults\vault.v1.0.mdvault`), no qual os primeiros 4 KB guardam um cabeçalho espelhado em dois slots legível antes do login e o banco SQLCipher criptografado começa no byte `4096`, acessado pelo VFS nativo `mdvault` (`MdVaultVfs`).

![Estrutura interna de um arquivo .mdvault](../images/mdvault-structure.png)

```mermaid
flowchart LR
    subgraph File["Arquivo único .mdvault"]
        direction LR
        H["Cabeçalho 4 KB (Slots A/B)\nSchemaVersion · SeriesLabel\nMinAppVersion · VaultId\nUiLanguage · DialCode\nLastDataWriteAtUtc"]
        DB["Banco SQLCipher (+4096 bytes)\nVFS nativo 'mdvault' · WAL FULL\nTabelas EF Core · VaultSettings (CurrencyCode) · _vault_schema_history"]
    end

    Pwd["Senha ou Chave de Recuperação"] --> KDF["Argon2id (64 MiB)"]
    KDF --> KEK["KEK (AES-256-GCM)"]
    KEK -->|Desencapsula| MK["Master Key (32 bytes)"]
    MK -->|PRAGMA key| DB
```

Na criação do cofre, o `VaultCrypto` gera uma Master Key aleatória de 32 bytes e a encapsula separadamente para a senha e para a chave de recuperação de 160 bits, de modo que trocar a senha reencapsula apenas o envelope de senha sem precisar recriptografar o banco inteiro. Preferências sensíveis, como a moeda (`CurrencyCode`), ficam gravadas dentro da tabela cifrada `VaultSettings` e só são carregadas depois da autenticação.

O banco opera em modo WAL com `synchronous=FULL` e verifica o resultado de `PRAGMA wal_checkpoint(TRUNCATE)` ao fechar o cofre, preservando os arquivos `-wal` e `-shm` caso algum leitor impeça o truncamento. Se o cabeçalho apontar um `SchemaVersion` superior ao suportado ou um formato incompatível, a abertura é recusada sem modificar o arquivo, mantendo disponível o painel pré-login de restauração comparativa de backups.

Quando o aplicativo roda a partir de uma pasta portátil ou pendrive, o `AppDeploymentEnvironment` ativa o modo portátil, desliga logs automáticos de diagnóstico, dispensa o registro na inicialização do Windows e mantém a pasta padrão de cofres ao lado do executável; o modo detectado aparece nas telas de Configurações e Sobre.

![Modo portátil vs instalação no perfil do usuário](../images/portable-vs-installed.png)

## Fluxo de desbloqueio, sessão e bloqueio

```mermaid
sequenceDiagram
    actor User as Usuário
    participant Gate as VaultGateViewModel (Pré-Login)
    participant Vault as VaultSessionService
    participant App as MainViewModel (Pós-Login)

    User->>Gate: Escolhe idioma ou informa senha
    Gate->>Vault: UnlockWithPasswordAsync(password)
    Vault->>Vault: Lock exclusivo + Argon2id + AES-GCM
    Vault-->>App: IUnlockedVaultSession ativa
    App->>App: Carrega módulos e inicia IdleLockMonitor / Worker
    Note over App,Vault: Ctrl+Shift+L ou inatividade limpa estado sensível e volta ao Gate
```

## Sincronização manual Google (Pull antes de Push)

Enquanto o worker em segundo plano reconcilia apenas alertas locais, a sincronização com o Google só acontece sob demanda quando você dispara a ação manualmente.

```mermaid
flowchart LR
    Start["Clique em Sincronizar"] --> Probe["GoogleCompatibilityProbe\nVerifica manifesto remoto"]
    Probe --> Pull["1. Pull Incremental\n(syncToken / ETag)"]
    Pull --> Check{"Edição local +\nETag remoto mudou?"}
    Check -->|Sim| Conflict["Bloqueia Push (NeedsAttention)\nSalva snapshot de conflito 3-way"]
    Conflict --> Resolve["Resolve na Auditoria\nManter Local · Usar Nuvem · Mesclar"]
    Check -->|Não| Push["2. Push do Outbox\nUpserts e exclusões pendentes"]
    Push --> Done["Atualiza BaseSnapshot,\nETag e SyncToken"]
```

No cofre privado do Google Drive, o `GooglePrivateVaultSyncService` mantém o manifesto cifrado `meridian-remote-head.json` (com rastreamento de `ActiveSegmentGenerationId`), oferece prévia estritamente somente leitura (`InspectRemoteAsync`), gera cópias rotativas locais antes de exclusões remotas e preserva backups manuais independentes fora da janela de compactação de 30 dias.

## Domínios de dados (`MeridianDeskDbContext`)

Os mapeamentos do Entity Framework ficam divididos por domínio em `src/MeridianDesk.Infrastructure/Persistence/Configurations/`.

```mermaid
erDiagram
    Person ||--o{ PersonPhone : "telefones"
    Person ||--o{ PersonEmail : "e-mails"
    Person ||--o{ PersonProvenance : "origem"

    ConnectedAccount ||--o{ CalendarSource : "agendas"
    ConnectedAccount ||--o{ TaskListSource : "listas"
    ConnectedAccount ||--o{ SyncOutboxItem : "outbox"
    CalendarSource ||--o{ ScheduleEvent : "eventos"
    TaskListSource ||--o{ TodoTask : "tarefas"

    PaymentAccount ||--o{ Purchase : "compras"
    Purchase ||--o{ FinancialObligation : "parcelas"
    FinancialObligation ||--o{ SettlementEntry : "baixas"

    SubscriptionItem ||--o{ SubscriptionNote : "histórico"
    NoteGroup ||--o{ NoteItem : "notas"
    AlertItem ||--o{ AlertHistoryEntry : "auditoria"
```

## Mapa de diretórios

| Caminho | Responsabilidade |
| :--- | :--- |
| `src/MeridianDesk.Core/` | Modelos de domínio, cálculos puros, `Contexts/`, `VaultCrypto`, `MdVaultHeader`, `Ports/` e `Resources/` (EN / PT-BR). |
| `src/MeridianDesk.Infrastructure/` | `Persistence/` (EF Core + `MdVaultVfs`), `Vault/`, `DataTransfer/` (CSV, `.xlsx`, JSON e Copiar/Mover), `Deployment/`, `Sync/`, `Accounts/`, `Alerts/`, `Finance/`, `Focus/`, `Notes/`, `People/` (incl. `Import/`), `Subscriptions/` e `Today/`. |
| `src/MeridianDesk.Integrations.Google/` | `Auth/`, `Rest/`, `Sync/`, `PrivateVault/`, `Transfers/` e `DependencyInjection/`. |
| `src/MeridianDesk.App/` | `Shell/` (`MainWindow`, `FocusDockWindow`, `FloatingBannerWindow`), `Features/` (`Finance/`, `VaultGate/`), `ViewModels/`, `Services/`, `Converters/`, `Resources/` e `Assets/`. |
| `native/sqlcipher/` | Script de compilação C++ reproduzível, `win-x64/e_sqlcipher.dll` e checksum `.sha256`. |
| `scripts/` | `publish-win-x64.ps1` (build, testes, ZIP e smoke test) e `clean-workspace.ps1` (limpeza local de manutenção). |
| `tests/` | `MeridianDesk.Core.Tests/`, `MeridianDesk.Tests/` e `Fixtures/`. |
