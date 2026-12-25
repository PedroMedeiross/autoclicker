# AutoClicker

Autoclicker para Windows com gravador de movimentos do mouse. É um único `.exe`, sem instalação.

## O que ele faz

**Clique automático**

- Intervalo em minutos, segundos e milissegundos
- Botão esquerdo, direito ou do meio, com clique simples ou duplo
- Clica onde o mouse estiver ou sempre no mesmo ponto
- Roda até você parar ou por uma quantidade de cliques

**Gravar movimento**

- Grava cliques, arrastes, movimentos e a roda do mouse (não grava o teclado)
- Reproduz também o giro de câmera de jogos 3D, em que o cursor fica preso enquanto você arrasta
- Velocidade, pausa e número de repetições ajustáveis
- Cada gravação é salva sozinha e pode ser renomeada, copiada, importada ou excluída

## Atalhos

| Tecla | Ação |
| --- | --- |
| F6 | Começa e para os cliques |
| F7 | Começa e termina a gravação |
| F8 | Reproduz e para a gravação |

Com algo rodando, qualquer um dos três para tudo. Para trocar um atalho, clique nele no rodapé do aplicativo.

## Como gerar o programa

Precisa de Windows 10 ou 11 de 64 bits. O compilador usado já vem no Windows. Execute:

```
codigo\compilar.bat
```

O `AutoClicker.exe` aparece na pasta principal do projeto.

## Onde ficam as gravações

Em `Documentos\AutoClicker\gravacoes`, um arquivo `.macro` por gravação. Você pode mover o `.exe` para qualquer lugar sem perder nada.

## Limites

- Uma gravação usa posições da tela: reproduza com o jogo no mesmo tamanho e lugar em que gravou.
- Abaixo de uns 5 ms, a velocidade real depende do PC.
- O aplicativo não clica em cima da própria janela.
- Alguns jogos proíbem autoclick e podem punir a conta. Confira as regras antes de usar.

## Código

| Arquivo | Conteúdo |
| --- | --- |
| `codigo/Native.cs` | Funções do Windows, temporizador e envio de eventos do mouse |
| `codigo/Engine.cs` | Cliques, gravação e reprodução |
| `codigo/App.cs` | Comportamento da janela, arquivos e configurações |
| `codigo/MainWindow.xaml` | Aparência da janela |
