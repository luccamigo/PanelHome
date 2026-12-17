# Changelog

Formato simples, em português. A versão segue `vMAJOR.MINOR.PATCH`.

## [Não lançado]

- Repositório público inicial com o código atual do PanelOS.

### Adicionado

- Página Áudio no tablet: volume e mudo por programa, microfone com mudo ou segurar para falar,
  e troca do dispositivo padrão de saída e entrada. Pode ser ocultada nas Configurações.
- Página Uso no tablet: cota usada do Codex e do Claude Code, renovação e sessões ativas. A leitura
  do Claude Code é ligada e desligada por um botão no Control Center.
- Troca automática de página: jogo aberto leva a Computador, chamada a Áudio, aviso importante a Avisos
  e cota de IA acima de 90% a Uso. Avisa 5 segundos antes, volta sozinho e cada situação pode ser desligada.
- Página de Atalhos ligada a um programa: escolha o programa em Stream Deck no Control Center, e o tablet
  abre a página quando ele vem para a frente no PC.
- Relógio escuro à noite no tablet: no horário escolhido, depois de 5 minutos sem toque, com o brilho no mínimo.
  Pedidos do Claude Code e avisos de erro continuam aparecendo.
- Botão em Configurações para prender o tablet no PanelOS, com a fixação de tela do próprio Android.
- Página Homelab no tablet: containers e alertas do Zelador pela rede Tailscale e testes de até 3 repositórios
  públicos do GitHub. Só leitura, ligada no Control Center com um token de papel Leitor.
- Cartão rotativo no Painel do tablet: Mídia, Uso, Avisos e Homelab no mesmo espaço. Arraste para cima ou para
  baixo, ou espere 15 segundos. Cartões vazios são pulados e, com música tocando, ele fica em Mídia.
- Modo Desktop abre no tamanho da tela do tablet quando o monitor virtual oferece esse tamanho. Se não oferecer,
  abre no padrão, e o tablet mostra qual resolução está em uso.
- Encerrar um processo pelo tablet, segurando o botão por 1,2 segundo. Vem desligado: ligue em Integrações no
  Control Center. Processos do sistema, do PanelOS e do OpenBot continuam protegidos.
- Wi-Fi no dia a dia: sem o cabo, o painel continua pela rede de casa; com o cabo, volta sozinho para ele. Vem
  desligado: ligue e pareie na página Wi-Fi do Control Center. Modo Desktop, microfone e encerrar processo só pelo cabo.
- Leve deslocamento das páginas do tablet a cada 4 minutos, contra marcas na tela.

### Corrigido

- Identificador COM de `IMMDeviceCollection`, que impedia listar os dispositivos de áudio do Windows.
- Queda da conexão do tablet com o PC ocupado: a lista de processos consultava de novo o dono de cada
  programa a cada leitura e segurava o envio de dados por vários segundos. Agora consulta uma vez por programa.
- Tela remota limitada a cerca de 64 leituras por segundo no Windows 11, que ignorava o temporizador rápido
  de programas sem janela.

## Como preencher

Para cada versão, liste em `Adicionado`, `Alterado`, `Corrigido` e `Removido` apenas o que
foi conferido em commits ou testes.
