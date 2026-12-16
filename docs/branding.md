# Identidade visual

O ícone do PanelOS é um painel com quatro teclas, igual no Android e no Windows.

| Elemento | Cor |
| --- | --- |
| Fundo, degradê do canto superior esquerdo ao inferior direito | `#172230` a `#070B11` |
| Moldura | `#75D6FF`, preenchida com `#101720` |
| Tecla superior esquerda | `#75D6FF` |
| Outras três teclas | `#4A93B8` |

## Android

`scripts/generate-android-launcher-icon.py` gera os vetores `ic_launcher_*.xml` (inclusive a camada
monocromática dos ícones temáticos) e os `.webp` para o Android 7. Não edite esses arquivos à mão:

```powershell
uv run --no-project --with pillow --with numpy python scripts/generate-android-launcher-icon.py
```

## Windows

O desenho fica em `windows/PanelOS.ControlCenter/Assets/PanelOS.svg` e vira `PanelOS.ico`, usado no
executável, na janela, na barra de tarefas e na bandeja:

```powershell
powershell.exe -NoProfile -STA ./scripts/generate-controlcenter-icon.ps1
```

Os dois scripts deixam prévias em `build/branding/`, fora do Git.
