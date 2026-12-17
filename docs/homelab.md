# Homelab no tablet

A página **Homelab** mostra quantos containers do servidor de casa estão rodando, quais têm problema, os alertas ativos do Zelador e o resultado dos testes de até três repositórios do GitHub. É só leitura: nada no PanelOS para, reinicia ou altera o servidor. Ela aparece depois de Uso e antes de Mídia.

## Conectar

1. No Zelador, crie um token de acesso com o papel **Leitor**. Ele aparece uma vez só.
2. No Control Center, em **Integrações**, cartão **Homelab · servidor e GitHub no tablet**, informe o endereço que você usa no navegador e o token, e escolha **Conectar**. O token só é guardado depois que uma leitura funciona.
3. Para o GitHub, escreva os repositórios no formato `dono/nome`, um por linha, e escolha **Aplicar repositórios**. Só repositórios públicos funcionam, porque nenhum login é usado.

**Desconectar** apaga do PC o endereço e o token. Para invalidar o token, revogue-o no Zelador. Para esconder a página, desligue **Página Homelab** nas Configurações do tablet.

## O que é lido

| Fonte | Leitura | Intervalo |
|---|---|---|
| Zelador | `containers_list` e `alerts_list`, as duas únicas operações que o PanelOS conhece | 2 min; 10 min depois de um token recusado |
| GitHub | execuções do Actions do push mais recente de cada repositório, pela API pública | 5 min |

- Só há leitura com um tablet compatível conectado. O Zelador registra cada uma no próprio histórico.
- Uma leitura perdida não limpa a página: a última vale por 5 minutos no Zelador e 15 no GitHub.
- Container **com problema** está reiniciando, morto ou com verificação de saúde falhando. Os que precisam de atenção vêm primeiro; a lista mostra até 60.
- Uma falha basta para **Testes falharam**. Execuções canceladas ou puladas não contam.

## Segurança

- O endereço deve ser `https` de um aparelho da rede Tailscale (`100.64.0.0/10`). Ao conectar, o PC aprende a autoridade certificadora do Zelador e, daí em diante, só confia nela. Se ela mudar, conecte de novo.
- O token fica criptografado para o usuário do Windows e nunca vai para o tablet, para o registro de eventos nem de volta para o Control Center.
- O papel Leitor é o que impede mudanças mesmo se o token vazar. Não use um token com outro papel.

## Contrato aditivo

`homelab` deve estar no `hello` e no `hello_ack`. O Host envia `homelab.state` ao conectar e quando algo muda. O tablet não envia nada.

| Campo | Conteúdo |
|---|---|
| `server.status` | `off`, `waiting`, `ready`, `unreachable` ou `refused` |
| `server.readAt` | hora da leitura em segundos Unix; só com `ready` |
| `server.running`, `server.total` | contagens, até 9999; `total` inclui os que não couberam na lista |
| `server.containers` | até 60: `name` (64 caracteres) e `state` (`running`, `stopped`, `problem`) |
| `server.alerts` | até 20 alertas ativos: `message` (160) e `severity` (`critical`, `warning`, `info`); ausente quando o Zelador não informou |
| `ci` | até 3: `repo` (140), `status` (`waiting`, `passed`, `failed`, `running`, `none`, `unavailable`) e, se houver, `branch` (64) e `at` |

Uma mensagem inválida é descartada sem derrubar a sessão. As fixtures ficam em `protocol-fixtures/homelab/`.
