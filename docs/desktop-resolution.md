# Resolução do modo Desktop

O tablet informa o tamanho da tela ao conectar. Quando o Desktop é aberto por ele, o PC usa esse tamanho
**somente se o monitor virtual já o oferece** (hoje 1920x1200, 1920x1080 e 1280x800). Senão, fica no
tamanho com que o Windows abriu o monitor, o padrão, e o tablet avisa.

- Aviso no tablet, ao aparecer a primeira imagem: 4 segundos com a resolução em uso, 8 segundos quando ela
  é diferente da tela.
- Girar o tablet só inverte a imagem (o app é sempre paisagem). Nada muda no PC com o Desktop aberto.
- Um monitor que já estava ligado, por exemplo aberto pelo Control Center, não muda de tamanho: o tablet só
  mostra qual está em uso.
- Nenhuma falha aqui impede o Desktop de abrir. Se o monitor não for identificado em cerca de 3 segundos,
  não há troca nem aviso.

## Protocolo

Recurso aditivo `desktop_mode_v1`, anunciado pelo host só a quem o pede:

- `hello`: `displayWidth` e `displayHeight`, em pixels reais e na horizontal. Fora de 640-3840 por 480-2160,
  ou com altura maior que a largura, é ignorado.
- `desktop_state` em `running`: `width`, `height` e `sizeFallback` (`true` quando não é o tamanho pedido).
  Só vai o tamanho conferido no monitor ligado, nunca o pedido.

Exemplos em `protocol-fixtures/control/hello_display.json` e `desktop_state_mode.json`.

## Como o PC troca

`WindowsPanelDisplayModeSelector` roda depois que o driver confirma o monitor e antes de publicar `running`,
então o vídeo já abre no tamanho final. Ele acha o monitor pela identidade PanelOS/PNL0001, testa a troca e
só então aplica, naquele monitor e sem gravar no registro: a próxima abertura parte do padrão de novo.

## Vídeo

O limite do host passou de 1280x800 para 1920x1200. O tablet só pede mais que 1280x800 quando a tela tem
esse tamanho e o decodificador declara suportá-lo na mesma taxa de quadros. Fluidez e atraso acima de
1280x800 ainda **não foram medidos em aparelho real**.
