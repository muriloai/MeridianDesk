# Guia de Release Manual

*[English](../RELEASING.md) · Português (Brasil) · [Índice da Documentação](README.md)*

As versões do Meridian Desk são geradas e publicadas **manualmente** a partir de uma máquina Windows x64 limpa, o que mantém o corte de versão sob controle, evita releases automáticas vazias a cada commit e permite conferir o pacote ZIP exato antes de subir no GitHub Releases.

## Fluxo completo de release

```mermaid
flowchart LR
    Bump["1. Atualizar Versão\nDirectory.Build.props"] --> Build["2. Rodar publish-win-x64.ps1\nRestore Bloqueado · Testes Release\nHash DLL · ZIP · --smoke"]
    Build --> Inspect["3. Conferir Saída\ndist/MeridianDesk-X.Y.Z-win-x64.zip\n+ .sha256"]
    Inspect --> Tag["4. Tag e GitHub Release\nAnexar ZIP + .sha256\nEscrever Notas da Versão"]
    Tag --> Clean["5. Limpar Workspace\nclean-workspace.ps1"]
```

## Pré-requisitos

- `git status` limpo no commit que você deseja publicar.
- Windows 10/11 x64 com o .NET 10 SDK compatível com [global.json](../../global.json).
- `native/sqlcipher/win-x64/e_sqlcipher.dll` íntegra e batendo com `e_sqlcipher.dll.sha256`.

## Passo 1: Definir o número da versão

Atualize `<Version>`, `<AssemblyVersion>` e `<FileVersion>` em [Directory.Build.props](../../Directory.Build.props) seguindo SemVer (por exemplo, `1.0.0` ou `1.0.1`) e faça o commit da atualização de versão.

## Passo 2: Compilar, testar, empacotar e validar localmente

Execute o script de empacotamento a partir da raiz do repositório:

```powershell
.\scripts\publish-win-x64.ps1
```

Antes de gerar os arquivos finais, o script verifica automaticamente:
1. Presença de `LICENSE`, `THIRD-PARTY-NOTICES.txt` e hash SHA-256 de `native/sqlcipher/win-x64/e_sqlcipher.dll`.
2. `dotnet restore MeridianDesk.slnx --locked-mode` e `dotnet test MeridianDesk.slnx -c Release --no-restore`.
3. Publicação independente (*self-contained*) `win-x64` em pasta temporária isolada (*staging*).
4. Versão do `MeridianDesk.exe`, hash de `e_sqlcipher.dll` e ausência de arquivos proibidos (scripts `.ps1`, logs, credenciais ou arquivos de cofre).
5. Geração de `dist\MeridianDesk-<versão>-win-x64.zip` e `dist\MeridianDesk-<versão>-win-x64.zip.sha256`.
6. Extração do ZIP em pasta temporária separada e execução de `MeridianDesk.exe --smoke`, confirmando código de saída `0` e zero arquivos residuais.

*(Para sobrescrever uma saída local já existente da mesma versão, passe `-Force`.)*

## Passo 3: Conferir checksums e publicar no GitHub Releases

1. Confirme os dois arquivos gerados em `dist/`:
   - `MeridianDesk-<versão>-win-x64.zip`
   - `MeridianDesk-<versão>-win-x64.zip.sha256`
2. Crie e envie a tag do commit da release:
   ```powershell
   git tag -a v<versão> -m "Release v<versão>"
   git push origin v<versão>
   ```
3. No GitHub, acesse **Releases → Draft a new release**, selecione a tag `v<versão>`, escreva um resumo objetivo das mudanças e anexe o `.zip` junto com o `.zip.sha256`.
4. Inclua nas notas o comando de verificação de hash para quem baixar o pacote e o aviso de que o Windows SmartScreen pode aparecer por se tratar de um binário comunitário sem assinatura comercial:
   ```powershell
   Get-FileHash .\MeridianDesk-<versão>-win-x64.zip -Algorithm SHA256
   ```

## Passo 4: Limpar artefatos locais

Depois de publicar a release no GitHub, remova `dist/` e eventuais logs temporários:

```powershell
.\scripts\clean-workspace.ps1
```
