# SQLCipher Community para Windows x64

Este diretorio contem o script de compilacao do SQLCipher Community nativo para `win-x64`.

## Versoes fixadas

- SQLCipher: `v4.6.1` (BSD-3-Clause)
- LibTomCrypt: `v1.18.2` (Unlicense)
- LibTomMath: `v1.3.0` (Unlicense)
- IronTcl: `8.6.7` (somente para gerar a amalgamacao durante o build)

## Como compilar

Execute no PowerShell em uma maquina Windows com Visual Studio Build Tools C++ x64:

```powershell
.\build-sqlcipher.ps1
```

A saida gerada e `native\sqlcipher\win-x64\e_sqlcipher.dll`.
