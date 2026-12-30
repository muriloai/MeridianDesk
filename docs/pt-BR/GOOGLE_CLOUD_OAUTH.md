# Configuração OAuth 2.0 no Google Cloud

*[English](../GOOGLE_CLOUD_OAUTH.md) · Português (Brasil) · [Índice da Documentação](README.md)*

O Meridian Desk não usa servidor intermediário: para sincronizar Contatos, Agenda, Tarefas ou o Cofre Privado cifrado no Drive, você cria gratuitamente uma credencial **App para computador** (*Desktop app*) no seu próprio Google Cloud Console e importa o arquivo `.json` no aplicativo.

## Como a conexão funciona

```mermaid
flowchart LR
    GC["1. Google Cloud Console\nCriar Projeto · Ativar APIs\nBaixar client_secret.json"] --> App["2. Meridian Desk\nImportar JSON em Configurações\nEscolher serviços"]
    App --> Browser["3. Login OAuth 2.0 PKCE\nNavegador -> 127.0.0.1/callback"]
    Browser --> Vault[("4. Cifrado no .mdvault\nAES-256-GCM")]
    Vault --> Sync["5. Sincronização Manual\nPull -> Auditoria 3-Way -> Push"]
```

## Passo 1: Criar um projeto no Google Cloud

1. Acesse o [Google Cloud Console](https://console.cloud.google.com/).
2. Abra o seletor de projetos no canto superior esquerdo, escolha **Novo Projeto** (por exemplo, `Meridian Desk Pessoal`) e clique em **Criar**.

## Passo 2: Ativar apenas as APIs que você vai usar

Vá em **APIs e Serviços → Biblioteca** e habilite somente os módulos desejados:

| Módulo no Meridian Desk | API no Google Cloud |
| :--- | :--- |
| **Contatos** | **Google People API** |
| **Agenda** | **Google Calendar API** |
| **Tarefas** | **Google Tasks API** |
| **Cofre Privado (opcional)** | **Google Drive API** |

## Passo 3: Configurar a tela de permissão (modo Teste)

1. Acesse **Google Auth Platform → Visão geral / Público-alvo** (ou **APIs e Serviços → Tela de permissão OAuth**).
2. Clique em **Começar**, informe o nome `Meridian Desk` e seu e-mail de contato, e selecione **Externo**.
3. Na aba **Público-alvo**:
   - Mantenha o status em **Teste** (*Testing*), pois o uso pessoal não exige verificação comercial do Google.
   - Em **Usuários de teste**, clique em **+ Add users**, adicione todos os endereços `@gmail.com` que você pretende conectar (até 100 contas gratuitas) e clique em **Salvar**.

## Passo 4: Criar credencial Desktop App

1. Acesse **APIs e Serviços → Credenciais** (ou **Google Auth Platform → Clientes**).
2. Clique em **+ Criar credenciais → ID do cliente OAuth**.
3. Selecione obrigatoriamente **App para computador** (*Desktop app*), e não Aplicativo da Web, porque o fluxo PKCE exige callback local em `127.0.0.1`.
4. Clique em **Criar** e depois em **Fazer download do JSON**.

## Passo 5: Importar e conectar no Meridian Desk

1. Desbloqueie seu cofre e abra **Configurações → Contas Google**.
2. Expanda **Configuração OAuth do aplicativo** e clique em **Importar JSON...** para carregar o arquivo baixado.
3. Marque os serviços desejados e clique em **Conectar Google**.
4. No navegador, clique em **Continuar** na tela de aviso do modo *Teste* e confirme as permissões.
5. Assim que a autenticação concluir, a credencial fica criptografada com AES-256-GCM dentro do `.mdvault`, e você já pode apagar o `.json` da pasta `Downloads`.

## Passo 6: Sincronização manual, Drive e resolução de conflitos

Nenhuma alteração sobe para a nuvem escondida em segundo plano. Em **Sincronização e Auditoria**, você pode revisar as diferenças campo a campo (*Original do Google* vs. *Edição Local*) antes de publicar e, ao acionar **Sincronizar Google**, o aplicativo faz **Pull primeiro**; se um registro tiver sido alterado ao mesmo tempo no cofre e no Google, o envio é bloqueado para que você resolva em um clique (**Manter local**, **Usar nuvem** ou **Mesclar**).

No gerenciamento do **Cofre Privado no Drive**, você também conta com prévia estritamente somente leitura, backups manuais independentes (imunes à compactação de 30 dias), restauração local isolada, promoção de um backup manual para versão ativa e exclusão total verificada dos dados do Meridian no Drive mediante frase de confirmação.

![Auditoria 3-way e proteção contra conflitos](../images/google-3way-audit.png)

## Problemas comuns

| Sintoma | Causa e solução |
| :--- | :--- |
| **`403: access_denied`** no login | Seu e-mail ainda não foi adicionado em **Usuários de teste** (Passo 3). |
| **`403 Forbidden`** ao sincronizar | A API daquele módulo não foi ativada na **Biblioteca** (Passo 2), ou o serviço precisa ser desativado na conta. |
| **Aviso de esquema remoto mais novo** | Outro dispositivo sincronizou com uma versão mais recente do aplicativo; o uso offline local continua liberado até você atualizar. |
