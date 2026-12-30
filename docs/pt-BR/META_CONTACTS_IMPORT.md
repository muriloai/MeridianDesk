# Importação de Contatos da Meta (Facebook e Instagram)

*[English](../META_CONTACTS_IMPORT.md) · Português (Brasil) · [Índice da Documentação](README.md)*

Como a Meta não oferece uma API aberta de sincronização de contatos para aplicativos desktop, o Meridian Desk lê os arquivos oficiais **JSON/ZIP** exportados pela Central de Contas de forma **100% offline**, diretamente na sua máquina.

## Como o fluxo offline funciona

![Pipeline offline de importação JSON/ZIP da Meta](../images/meta-offline-import.png)

```mermaid
flowchart LR
    Meta["1. Central de Contas Meta\nExportar Conexões em JSON (.zip)"] --> Parse["2. Parser Local em Memória\nLê o .zip direto\n(não precisa descompactar)"]
    Parse --> Match{"3. Deduplicação\nOrigem · Telefone · E-mail · Nome"}
    Match -->|Novo| Create["Cria Contato +\nRegistra Procedência"]
    Match -->|Já importado| Skip["Ignora sem duplicar"]
    Match -->|Possível duplicado| Review["Cartão de Revisão em Contatos\nMesclar ou Manter Separado"]
```

## Passo 1: Solicitar a exportação na Central de Contas

1. Acesse a [Central de Contas da Meta (Suas informações e permissões)](https://accountscenter.meta.com/info_and_permissions).
2. Clique em **Baixar suas informações** (ou **Exportar suas informações**) e depois em **Baixar ou transferir informações**.
3. Selecione os perfis desejados (**Facebook**, **Instagram** ou ambos) e avance.

## Passo 2: Selecionar apenas contatos e conexões

Escolha **Tipos específicos de informações** para gerar um pacote leve em poucos minutos:

- **Facebook:** *Conexões → Amigos* (`friends_v2`) e, opcionalmente, *Contatos sincronizados / Agenda de contatos* (`address_book.json`).
- **Instagram:** *Conexões → Seguidores e seguindo* e, se disponível, *Contatos sincronizados*.

Avance e escolha **Baixar no dispositivo**.

## Passo 3: Escolher o formato JSON (obrigatório)

| Opção | Valor recomendado | Por quê |
| :--- | :--- | :--- |
| **Intervalo de datas** | **Desde o início** (*All time*) | Inclui conexões antigas. |
| **Formato** | **JSON** | **Obrigatório**, pois o formato HTML padrão não pode ser importado. |
| **Qualidade da mídia** | Baixa | Sem fotos ou vídeos, o arquivo ZIP fica bem pequeno. |

Clique em **Criar arquivos**.

## Passo 4: Baixar e importar no Meridian Desk

1. Quando a Meta avisar que o pacote ficou pronto, baixe o `.zip` sem precisar descompactar.
2. No Meridian Desk, abra **Contatos → Importar Meta** (ou **Configurações → Importação de Contatos Meta**) e selecione o `.zip` ou `.json`.

## Passo 5: Revisar duplicatas

Contatos novos são criados imediatamente com procedência (`MetaFacebook` ou `MetaInstagram`), enquanto possíveis duplicatas ou homônimos aparecem no cartão **REVISÃO DE IMPORTAÇÃO** no topo de Contatos, onde você decide entre **Mesclar** (preservando anotações locais) ou **Manter separado** (gravando a escolha para futuras importações).

## Dicas rápidas

- **Se exibir `"0 novos importados"`:** confira se o formato no Passo 3 foi alterado de **HTML** para **JSON**.
- **Privacidade:** apague o `.zip` da pasta `Downloads` depois de importar, porque o arquivo exportado pela Meta não é criptografado.
