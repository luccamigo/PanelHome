# Wi-Fi no dia a dia

Com o interruptor ligado no Control Center e o tablet pareado, o painel continua pela rede de casa quando o cabo sai.
Vem desligado. O pareamento está em [wifi-tablet.md](wifi-tablet.md) e as primitivas em [wifi-core.md](wifi-core.md).
O [listener de bancada](wifi-bench.md) continua existindo para testes, com dados sintéticos.

## O que passa pelo Wi-Fi

| Função | Wi-Fi | Cabo |
|---|---|---|
| Painéis, Computador, Processos (leitura), Uso, Homelab, Avisos | ✓ | ✓ |
| Stream Deck, mídia, volume, mixer por programa e dispositivo de saída | ✓ | ✓ |
| Microfone e dispositivo de entrada | — | ✓ |
| Modo Desktop (tela, toque, vídeo) | — | ✓ |
| Encerrar processo | — | ✓ |

A restrição é do PanelHost (`PanelClientSession`, `overWifi`): ele não anuncia essas funções e recusa os comandos,
mesmo que o tablet os envie.

## Cabo primeiro

- No tablet, `WifiController.reconcile` é o único ponto que decide. O Wi-Fi só roda com interruptor ligado, PC pareado
  e cabo ocioso. O cabo está ocioso quando a recuperação USB publica `WAITING_FOR_USB` (a sessão anterior já foi
  fechada) e deixa de estar assim que uma sessão USB é aberta. `PanelSessionServiceRuntime` recusa uma sessão Wi-Fi
  que chegue depois da sessão do cabo.
- No PC, uma sessão Wi-Fi termina quando o cabo conecta, e o registro dela é recusado enquanto ele está conectado.
- Com o Wi-Fi permitido e nenhum acessório, o app espera o cabo em vez de tentar ADB/TCP. Um pedido explícito de ADB
  (`transport=adb` ou token de desenvolvimento) continua valendo.
- O PC só aceita a primeira conexão de um aparelho novo por 60 s. Se o pareamento termina com o cabo em uso, o app faz
  uma conexão curta para confirmar e a fecha. Se ela falhar quatro vezes, com espera entre elas, o pareamento é
  descartado no tablet. Cancelar ou esquecer o PC nesse intervalo também descarta.

## Firewall

Uma regra de entrada, `PanelOS Wi-Fi`: TCP 40001 (pareamento) e 40002 (sessão), só perfil Privado, só a mesma
sub-rede, sem nome de programa, para sobreviver às atualizações. O botão **Autorizar no Windows** pede a aprovação
(UAC) uma vez. O PanelHost só abre as portas com a regra exatamente assim e com a rede já marcada como Privada; ele
nunca muda o perfil da rede e recusa rodar elevado. Como a regra não cita um programa, outro programa do PC poderia
escutar nessas portas enquanto o PanelHost não as usa, e seria alcançável só pela rede local.

Para remover, em um terminal como administrador:

```powershell
netsh advfirewall firewall delete rule name="PanelOS Wi-Fi"
```

Sem a regra, o PanelHost fecha as portas em até 30 s. Desligar o interruptor fecha na hora e mantém a regra.

## Quem entra

Só um aparelho aprovado no Control Center, com TLS 1.3 nos dois sentidos e chave guardada no Keystore do tablet.
Revogar no Control Center encerra a sessão, e funciona também com o Wi-Fi desligado. A porta de pareamento só escuta
com um convite aberto. Cada endereço da rede tem seu próprio limite de conexões (4 ao mesmo tempo, 12 por minuto) e há
um total para todos (16 e 60), para um aparelho barulhento não impedir o tablet de conectar.

- O certificado do tablet vale 1 ano. Depois disso, pareie de novo.
- O certificado do PC se renova sozinho, mesmo vencido, e o tablet não precisa de nada.
- Se o PanelHost terminar de modo sujo, a recuperação é automática no uso diário e só **remove** acesso: no pior caso,
  todos os aparelhos são revogados e precisam parear de novo.
- O tablet só conecta ao endereço do pareamento. Se o roteador der outro IP ao PC, pareie de novo ou reserve o
  endereço do PC no roteador. Não há descoberta na rede.

- Se o PC não conseguir gravar a lista de aparelhos, a porta fecha e o serviço tenta de novo.
- Se o desligamento não puder ser gravado, o Wi-Fi fecha assim mesmo, a página avisa que ele pode voltar ao reiniciar e
  a gravação é repetida.
- O log registra que um aparelho foi aprovado ou revogado, sem nome nem chave.
- Limite conhecido: um programa rodando na mesma conta do Windows fala com o PanelHost como o Control Center, e poderia
  ligar o Wi-Fi ou aprovar um aparelho. Confira a lista de aparelhos se algo parecer estranho.

## Bancada com o uso diário

O serviço diário é dono do pipe de administração e da identidade. Feche o PanelHost antes de usar `--wifi-bench`.

## Ainda não comprovado

A regra criada por UAC, a troca cabo → Wi-Fi → cabo com o tablet real, e o comportamento com o tablet bloqueado ou
suspenso. Os testes automáticos cobrem o serviço com rede simulada em loopback, as funções negadas e as decisões do app.
