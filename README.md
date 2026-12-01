# Meridian Desk

Meridian Desk é um organizador pessoal portátil contando com gerenciamento de contatos, agendamentos e financeiro, focado em Windows e com cofre local criptografado.

![Painel Hoje do Meridian Desk](docs/images/meridian-desk-preview.jpg)

## Recursos

- **Cofre local criptografado**</br>
  Criação no primeiro uso, desbloqueio com foco imediato, bloqueio por inatividade ou bloqueio do Windows, recuperação por chave independente, backup criptografado, restauração e migração automática com verificação de integridade.

- **Hoje e Central de alertas**</br>
  Navegação diária dentro do horizonte configurável (7, 15 ou 30 dias), visão consolidada do período, cartões diferenciados por categoria (aniversários incluindo 29 de fevereiro, compromissos, tarefas, vencimentos e renovações), confirmação antes de remover alertas, dispensa por ocorrência e histórico rastreável com restauração.

- **Agenda e Tarefas**</br>
  Calendário mensal interativo com visão diária de compromissos e aba dedicada de tarefas inspirada no Google Tasks, suportando listas personalizadas, destaque com estrela, prazo opcional, lembrete de horário, repetição automática e checklist de subtarefas.

- **Pessoas e importação**</br>
  Cadastro de contatos, filtros por aniversários e silenciados, normalização para WhatsApp (`https://wa.me/`), importadores locais JSON e ZIP da Meta, revisão de duplicados e mesclagem com preservação de observações e procedência.

- **Integração Google (opcional)**</br>
  OAuth 2.0 desktop com PKCE, configuração de Client ID/Secret ou importação do JSON OAuth do Google Cloud diretamente em Configurações, suporte a múltiplas contas por cofre e sincronização incremental para People, Calendar e Tasks.

- **Financeiro, Assinaturas e Notas**</br>
  Compras à vista, parceladas com distribuição exata de centavos e recorrentes, ciclos de fatura configuráveis, gráfico mensal de volumetria diária e liquidez, agrupamento por quem recebe, baixa parcial ou em lote de fatura, projeção mensal com primeira data de insuficiência, exportação CSV e JSON, assinaturas com controle de pagador e notas organizadas em grupos.

## Requisitos e compilação

- Windows 10 ou 11 x64
- .NET 10 SDK (`global.json`)
- Visual Studio Build Tools C++ x64 e Tcl (somente caso deseje recompilar `native/sqlcipher/win-x64/e_sqlcipher.dll`)

Para compilar o binário nativo do SQLCipher Community:

```powershell
.\native\sqlcipher\build-sqlcipher.ps1
```

Para executar os testes MSTest:

```powershell
dotnet test
```

Para gerar o pacote ZIP autocontido para `win-x64`:

```powershell
.\scripts\publish-win-x64.ps1
```

## Licença

Código próprio sob a [Licença MIT](LICENSE). Os avisos dos componentes de terceiros estão em [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) e na tela Sobre do aplicativo.
