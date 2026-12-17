# Changelog

Formato simples, em português. A versão segue `vMAJOR.MINOR.PATCH`.

## [Não lançado]

- Repositório público inicial com o código atual do PanelOS.

### Adicionado

- Página Áudio no tablet: volume e mudo por programa, microfone com mudo ou segurar para falar,
  e troca do dispositivo padrão de saída e entrada. Pode ser ocultada nas Configurações.
- Página Uso no tablet: cota usada do Codex e do Claude Code, renovação e sessões ativas. A leitura
  do Claude Code é ligada e desligada por um botão no Control Center.

### Corrigido

- Identificador COM de `IMMDeviceCollection`, que impedia listar os dispositivos de áudio do Windows.
- Queda da conexão do tablet com o PC ocupado: a lista de processos consultava de novo o dono de cada
  programa a cada leitura e segurava o envio de dados por vários segundos. Agora consulta uma vez por programa.

## Como preencher

Para cada versão, liste em `Adicionado`, `Alterado`, `Corrigido` e `Removido` apenas o que
foi conferido em commits ou testes.
