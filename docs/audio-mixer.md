# Mixer de áudio no tablet

A página **Áudio** controla o som do PC: volume geral, volume e mudo de cada programa, microfone e dispositivos padrão. Ela aparece depois de Avisos e antes de Mídia.

## Usar

1. Com Host e tablet conectados e ambos compatíveis, abra **Áudio** no carrossel. Para esconder a página, desligue **Página Áudio** nas Configurações.
2. **Programas** lista quem tem uma sessão de áudio no Windows. Vários processos do mesmo programa aparecem como um só.
3. **Microfone, Ligar e desligar**: um toque abre ou silencia o microfone padrão.
4. **Microfone, Segurar para falar**: ao escolher, o microfone fica mudo. Ele abre enquanto o dedo está no botão e fecha ao soltar.
5. **Dispositivos** troca a saída e a entrada padrão do Windows, inclusive para comunicações.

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

- `id`: 16 caracteres hexadecimais minúsculos, derivados por hash. Caminho do executável, número do processo e identificador do dispositivo não saem do PC. O Host só aceita ids que estão na última leitura.
- Limites: 24 programas, 16 dispositivos por lista, nomes de até 64 caracteres sem caracteres de controle ou de direção.
- Volume: 0 a 100. O tablet limita o envio durante o arraste e a fila guarda só o último volume de cada programa.
- O Windows é lido uma vez por segundo, somente com um tablet compatível conectado.

## Segurança do microfone

A regra de fechar fica no Host, não no tablet. Enquanto o botão está pressionado, o tablet repete o comando a cada 700 ms. Sem repetição por 2,5 s, o Host silencia o microfone. Ele também silencia ao receber o soltar, quando a sessão termina ou é substituída, quando o microfone padrão muda e quando o Host encerra normalmente. Um mudo recusado pelo Windows é tentado de novo.

Limite conhecido: se o processo do Host for morto à força, ou o PC travar, com o botão pressionado, o microfone fica aberto até alguém silenciá-lo.

## Troca de dispositivos

O Windows não oferece uma API pública para trocar o dispositivo padrão; o Host usa a interface COM `IPolicyConfig`, não documentada. Se uma versão do Windows deixar de aceitá-la, `canSwitchDevices` passa a `false` e só o cartão Dispositivos desaparece. Volume, mudo e microfone usam a API pública.

## Verificação

Os testes cobrem o serviço com Windows simulado (prazo do botão, desconexão, troca de microfone, repetição do mudo), negociação e peers antigos, fixtures nos dois runtimes, fila de comandos e a tela com toque, arraste, pausa do app e desconexão.

Roteiro físico, com Host e APK da mesma versão: mudar volume e mudo de dois programas tocando; segurar, deslizar o dedo e soltar; segurar e desconectar o tablet, conferindo o mudo no Windows em até 3 s; trocar para outro dispositivo e voltar.
