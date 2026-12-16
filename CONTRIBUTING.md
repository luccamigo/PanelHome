# Contribuição

1. Abra uma issue descrevendo o problema ou a mudança antes de um pull request grande.
2. Crie uma branch a partir de `main`.
3. Rode os testes relevantes antes de enviar:
   - `.\gradlew.bat test` (Android)
   - `dotnet test windows\PanelHost.Tests` (Windows)
4. Não inclua segredos, chaves de assinatura (`*.keystore`, `*.jks`), caminhos pessoais
   nem logs com dados do usuário.
5. Descreva no pull request o que mudou e como foi verificado.

## Dependências

As versões e os hashes das dependências do build ficam no repositório. Se algo mudar sem que estes arquivos mudem
junto, a restauração ou o build para com erro. **Não contorne o erro**: confira a origem do pacote antes de atualizar.

**Windows (NuGet)**: `windows/*/packages.lock.json`, em modo travado por padrão. Depois de trocar uma versão de propósito:

```powershell
dotnet restore windows\PanelOS.sln -p:RestoreLockedMode=false --force-evaluate
```

O `nuget.config` da raiz só aceita pacotes do nuget.org, mesmo que o PC tenha outras fontes. No GitHub Actions e no
empacotamento, `PanelRequirePinnedPackages=true` proíbe desligar o modo travado, trocar a versão da biblioteca de sensores ou usar um projeto sem o `packages.lock.json` versionado.

**Android (Gradle)**: `gradle/verification-metadata.xml`, com SHA-256. Depois de trocar uma versão de propósito:

```powershell
.\scripts\update-gradle-verification.ps1
```

O script acrescenta os hashes novos, inclusive os do `aapt2` do Linux e do macOS, que um PC com Windows não baixa sozinho.
Entradas de versões antigas não saem sozinhas: apague-as à mão.

Revise o diff desses arquivos no pull request: só devem aparecer pacotes que você pretendia mudar. Ficam fora dessa
verificação os `sources`/`javadoc` que só o Android Studio lê, o SensorProbe compilado de propósito com outra versão da
biblioteca de sensores para comparação, o SDK do .NET (`global.json` aceita a linha 8.0 a partir da 8.0.400), o JDK e o
SDK do Android (baixados pelo Gradle/`sdkmanager`) e as imagens do Android que o Robolectric baixa só para os testes.
