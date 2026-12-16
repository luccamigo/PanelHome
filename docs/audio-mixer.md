# Mixer de áudio no tablet

A página **Áudio** controla o som do PC: volume geral, volume e mudo de cada programa, microfone e dispositivos padrão. Ela aparece depois de Avisos e antes de Mídia.

## Usar

1. Com Host e tablet conectados e ambos compatíveis, abra **Áudio** no carrossel. Para esconder a página, desligue **Página Áudio** nas Configurações.
2. **Programas** lista quem tem uma sessão de áudio no Windows. Vários processos do mesmo programa aparecem como um só.
3. **Microfone, Ligar e desligar**: um toque abre ou silencia o microfone padrão.
4. **Microfone, Segurar para falar**: ao escolher, o microfone fica mudo. Ele abre enquanto o dedo está no botão e fecha ao soltar ou ao sair do botão. Voltar com o dedo não reabre: toque de novo.
5. **Dispositivos** troca a saída e a entrada padrão do Windows. O dispositivo de comunicações só acompanha quando era o mesmo; se você escolheu outro para chamadas, ele é mantido. Com o microfone mudo, a entrada escolhida também começa muda.

Ao sair do modo Segurar para falar, ou se o tablet desconectar nesse modo, o microfone **continua mudo** no PC. Abra-o pelo tablet ou pelo Windows. Se alguém abrir o microfone pelo Windows durante o modo, essa escolha vale e o modo termina.

## Contrato aditivo

`audio_mixer` deve estar tanto no `hello` quanto no `hello_ack`. Sem negociação, nenhuma mensagem do mixer é trocada, a página não aparece e os demais recursos continuam funcionando. A versão do protocolo permanece 1.

| Direção | Mensagem | Conteúdo |
|---|---|---|
| Host → tablet | `audio_mixer.state` | `available`, `apps`, `microphone` (ausente sem microfone), `outputs`, `inputs`, `canSwitchDevices` |
| Tablet → Host | `command`, `audio_mixer.session_volume` | `targetId` do programa, `value` de 0 a 100 |
| Tablet → Host | `command`, `audio_mixer.session_mute` | `targetId` do programa, `enabled` |
| Tablet → Host | `command`, `audio_mixer.mic_mute` | `enabled`; também encerra o modo Segurar para falar |
| Tablet → Host | `command`, `audio_mixer.talk_mode` | `enabled` |
| Tablet → Host | `command`, `audio_mixer.talk` | `enabled`; `true` é repetido enquanto o botão está pressionado |
| Tablet → Host | `command`, `audio_mixer.set_default` | `targetId` do dispositivo |

As fixtures compartilhadas ficam em `protocol-fixtures/audio_mixer/`.

- `id`: 16 caracteres hexadecimais minúsculos, derivados por hash com uma chave nova a cada início do Host. Caminho do executável, número do processo e identificador do dispositivo não saem do PC. O Host só aceita ids que estão na última leitura.
- Limites: 24 programas, 16 dispositivos por lista, nomes de até 64 caracteres sem caracteres de controle ou de direção.
- Volume: 0 a 100. O tablet limita o envio durante o arraste e a fila guarda só o último volume de cada programa. Se o PC não confirmar o valor em 2 s, o controle volta ao valor real.
- O Windows é lido uma vez por segundo, somente com um tablet compatível conectado.

## Segurança do microfone

A regra de fechar fica no Host, não no tablet. Enquanto o botão está pressionado, o tablet repete o comando a cada 700 ms. Sem repetição por 2,5 s, o Host silencia o microfone. Ele também silencia ao receber o soltar, quando a sessão termina ou é substituída, quando o microfone padrão muda e quando o Host encerra. Um mudo recusado pelo Windows é tentado de novo. Cada mudo roda à parte das leituras: se uma leitura do áudio travar, o prazo continua valendo. Soltar o botão, sair do modo ou silenciar fecha na hora, sem esperar a leitura nem a fila de comandos, e cancela as aberturas anteriores que ainda esperavam a vez. Uma abertura que o Windows termina atrasada é silenciada em seguida, e o encerramento do Host repete um mudo recusado por até 2 s.

O Control Center pede ao Host que encerre por um evento do Windows (`Local\PanelOS-PanelHost-Stop-<pid>`) e só o encerra à força se ele não terminar em 3 s. Antes de abrir um microfone, o Host o anota em `%LOCALAPPDATA%\PanelOS\open-microphones.json` e apaga a anotação depois que o Windows aceita o mudo. Ao iniciar, silencia o que estiver anotado.

Limites conhecidos: se o Host for morto à força ou o PC travar com o botão pressionado, o microfone fica aberto até o Host iniciar de novo ou alguém silenciá-lo. Se o próprio serviço de áudio do Windows deixar de responder ao pedido de mudo, o Host só consegue fechar quando ele voltar.

## Troca de dispositivos

O Windows não oferece uma API pública para trocar o dispositivo padrão; o Host usa a interface COM `IPolicyConfig`, não documentada. Se uma versão do Windows não a oferecer, ou se três trocas seguidas forem recusadas, `canSwitchDevices` passa a `false` e só o cartão Dispositivos desaparece. Volume, mudo e microfone usam a API pública.

## Verificação

Os testes cobrem o serviço com Windows simulado (prazo do botão, leitura e mudo travados, morte do Host, desconexão, troca de microfone, repetição do mudo), negociação e peers antigos, fixtures nos dois runtimes, fila de comandos e a tela com toque, arraste, pausa do app e desconexão.

Roteiro físico, com Host e APK da mesma versão: mudar volume e mudo de dois programas tocando; segurar, deslizar o dedo para fora e conferir que fechou; segurar e fechar o Control Center, conferindo o mudo no Windows; segurar e desconectar o tablet, conferindo o mudo no Windows em até 3 s; trocar para outro dispositivo e voltar.
