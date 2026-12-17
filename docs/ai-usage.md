# Uso do Codex e do Claude Code no tablet

A página **Uso** mostra quanto da cota de cada ferramenta já foi usado, quando cada janela renova, a hora da leitura e quantas sessões estão ativas. Ela aparece depois de Áudio e antes de Mídia.

## Usar

1. Com Host e tablet conectados e ambos compatíveis, abra **Uso** no carrossel. Para esconder a página, desligue **Página Uso** nas Configurações.
2. **Codex** não precisa de nada: o número aparece se houver sessões do Codex neste PC.
3. **Claude Code** começa desligado. No Control Center, em **Integrações**, o cartão **Claude Code · cota no tablet** mostra a mudança exata antes de **Ligar…**. **Desligar** desfaz a mudança.
4. A cota do Claude só se atualiza enquanto você usa o Claude Code: a cada resposta no terminal, e a cada poucos minutos quando outro programa o executa. O tablet mostra a hora da última leitura.

A barra fica amarela a partir de 90%. Quando uma janela renova depois da leitura, a página diz **Janela renovada** em vez de repetir a porcentagem antiga.

## De onde vêm os números

Tudo é lido de arquivos do próprio usuário neste PC. Não há login, chave nem acesso à rede.

| Ferramenta | Fonte | Sessão ativa |
|---|---|---|
| Codex | linha `token_count` mais recente em `%CODEX_HOME%\sessions` (padrão `~\.codex\sessions`) | arquivo de sessão alterado nos últimos 5 min |
| Claude Code | a leitura mais nova entre `rate_limits`, que o Claude Code entrega à [linha de status](https://code.claude.com/docs/en/statusline) no terminal, e `cachedUsageUtilization`, que ele guarda em `~\.claude.json` | arquivo de sessão em `~\.claude\projects` alterado nos últimos 5 min |

Os arquivos de sessão guardam conversas privadas. Do Codex, o Host procura as linhas de cota no final dos arquivos recentes e usa só os números delas. Do Claude, o Host olha somente a data dos arquivos de sessão, nunca o conteúdo. De `~\.claude.json`, usa só as porcentagens, as renovações e a hora da leitura. Conta, plano, projeto e texto de conversa não são enviados ao tablet nem gravados.

## O que o botão Ligar faz

Copia `PanelOS.ClaudeHook` para `%LOCALAPPDATA%\PanelOS\statusline\` e acrescenta `statusLine` ao `settings.json` do Claude Code, com prévia, SHA-256 e backup, como o hook de permissões em [avisos locais](local-integrations.md). As duas entradas são independentes.

O Claude Code passa a executar essa cópia com o argumento `statusline`. Ela guarda em `usage.json`, na mesma pasta, as porcentagens, as renovações e a hora da leitura, e imprime uma linha curta no terminal, como `5 h: 12% | 7 dias: 41%`. Várias sessões abertas podem repetir um número antigo: dentro da mesma janela, um valor menor é ignorado, salvo se a leitura guardada tiver mais de um dia. Uma janela anterior à guardada é sempre ignorada. Cada processo abre `usage.json` com exclusividade para ler, comparar e gravar, e nunca cria o arquivo: depois de desligar, uma sessão aberta não o traz de volta.

Desligar apaga primeiro `usage.json` e depois tira a entrada e as cópias. Se o arquivo não puder ser apagado, nada muda e o Control Center avisa que o desligamento não foi concluído.

## Limites conhecidos

- `cachedUsageUtilization` não é um formato documentado. Se uma versão futura do Claude Code o mudar, a cota volta a aparecer só com o uso no terminal.
- Se o PC desligar no meio da gravação, a última cota do Claude se perde e a página espera a próxima leitura.
- Uma renovação mais distante que a duração da janela, com um dia de folga, é tratada como sem leitura.
- Se você juntar outro comando à linha de status do PanelOS, desligar mantém a sua linha, mas ela passa a chamar um programa que foi apagado.
- Do Codex, o Host olha os oito arquivos de sessão mais recentes e conserva a última cota encontrada. Logo depois de iniciar, se nenhum deles tiver cota, a página espera a próxima leitura.
- O Claude Code só informa a cota em assinaturas Pro e Max, depois da primeira resposta da sessão.
- Se já existir uma `statusLine` no `settings.json`, o PanelOS não a substitui e avisa.
- Se a pasta do usuário do Windows tiver espaço ou acento, a linha de status exige o Git Bash instalado.
- Ligar a cota depois do hook de permissões faz o cartão do hook dizer que o arquivo de configurações mudou depois. O hook continua funcionando.

## Contrato aditivo

`ai_usage` deve estar tanto no `hello` quanto no `hello_ack`. Sem negociação, nada é enviado e a página não aparece. A versão do protocolo permanece 1.

O Host envia `ai_usage.state` ao conectar e, a cada 15 s, só se algo mudou. O tablet não envia nada.

| Campo de `tools[]` | Conteúdo |
|---|---|
| `id` | `codex` ou `claude`; o tablet ignora ids que não conhece |
| `status` | `off` (não encontrado ou desligado), `waiting` (sem leitura ainda), `ready` |
| `activeSessions` | 0 a 99 |
| `readAt` | segundos Unix da leitura; só com `ready` |
| `windows[]` | até 4: `minutes`, `usedPercent` (0 a 100), `resetsAt` (segundos Unix), `renewed` |

`renewed` é decidido pelo relógio do PC. Uma mensagem inválida é descartada sem derrubar a sessão. As fixtures compartilhadas ficam em `protocol-fixtures/ai_usage/`.

## Verificação

Os testes cobrem a leitura dos arquivos com dados fictícios, a cópia instalada executada de verdade em pasta temporária, ligar e desligar sem tocar no hook de permissões, negociação e peers antigos, fixtures nos dois runtimes e a tela.

Roteiro físico: ligar pelo Control Center, abrir uma sessão nova do Claude Code no terminal, enviar uma mensagem e conferir os mesmos números no terminal e no tablet; desligar e conferir que a linha some e a página diz que a leitura está desligada.
