# Troca automática de página

O tablet abre sozinho a página que combina com o que acontece no PC e volta à anterior quando termina.

| Situação | Página | Quando termina |
|---|---|---|
| Jogo aberto | Computador | o jogo fecha; trocar de janela não conta |
| Chamada em andamento | Áudio | o programa solta o microfone |
| Aviso de erro ou atenção | Avisos | depois de um minuto |
| Codex ou Claude Code acima de 90% | Uso | depois de um minuto; só avisa de novo se a cota baixar e subir outra vez |
| Programa ligado a uma página de Atalhos em uso | a página ligada | outro programa fica na frente por 10 segundos, ou ele fecha |

Cada situação tem um botão em **Configurações → Trocar de página sozinho** e começa ligada.

## Como se comporta

- Um aviso de 5 segundos diz o motivo, com **Ficar** e **Ir agora**. **Ficar** vale até a situação terminar; para um programa, vale 30 minutos, porque ele vai e volta a cada troca de janela.
- Cada toque na tela recomeça os 5 segundos. A volta também espera 5 segundos sem toque.
- Se você mudar de página com a mão, ou abrir Desktop, Ambiente ou Configurações, o tablet não volta sozinho.
- Uma chamada durante um jogo abre Áudio e, ao terminar, volta para Computador. Se as duas situações chegarem juntas, há um aviso só.
- Não há troca fora do carrossel, com a tela apagada, com um pedido do Claude Code aberto ou com um detalhe de Computador aberto.
- Uma queda curta de conexão não encerra nem repete a situação. Uma página oculta nunca é aberta.

## De onde o PC tira a informação

Nada disso lê título de janela, linha de comando, memória de outro programa ou conteúdo de conversa.

- **Jogo**: o programa em primeiro plano está na lista de jogos que o próprio Windows mantém (`HKCU\System\GameConfigStore`). Para incluir um jogo que falta, abra-o, aperte **Win+G** e marque **Lembrar que isto é um jogo**. Iniciadores conhecidos são ignorados.
- **Chamada**: o registro do Windows de uso do microfone (`CapabilityAccessManager\ConsentStore\microphone`) mostra um programa de chamada ou navegador usando o microfone há pelo menos 10 segundos. A lista de programas fica em `PcContextService`; assistentes de voz que escutam o dia todo e jogos não contam.
- **Programa**: no Control Center, em Stream Deck, **Abrir com o programa** liga a página aberta no editor a um programa. Guarda só o nome do arquivo, como `Code.exe`, para continuar valendo depois de uma atualização. Cada programa abre uma página só, e só vale o perfil que está no tablet.

## Contrato aditivo

`pc_context` deve estar no `hello` e no `hello_ack`. O Host envia `pc_context.state` ao conectar e, a cada 2 s, só se algo mudou. O tablet não envia nada.

| Campo | Conteúdo |
|---|---|
| `game` | nome do jogo, até 64 caracteres; ausente sem jogo |
| `call` | nome do programa em chamada, até 64 caracteres; ausente sem chamada |
| `page` | id da página de Atalhos ligada ao programa na frente, até 128 caracteres; ausente sem programa ligado |
| `program` | nome desse programa, até 64 caracteres; vem sempre junto com `page` |

Uma mensagem inválida é descartada sem derrubar a sessão. As fixtures ficam em `protocol-fixtures/pc_context/`. Avisos e cotas usam as mensagens que já existiam.
