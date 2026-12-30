# Dock de Foco e Controle de Tempo

*[English](../FOCUS_DOCK.md) · Português (Brasil) · [Índice da Documentação](README.md)*

O Dock de Foco é a barra compacta de foco e controle de tempo (*time tracking*) do Meridian Desk, integrada diretamente às suas tarefas locais e do Google Tasks. Com ele, você acompanha uma tarefa por vez, atende interrupções sem perder o ponto anterior, ajusta minutos quando necessário e mantém o histórico de tempo gravado dentro do `.mdvault`.

## Como funcionam interrupções e recuperação

```mermaid
stateDiagram-v2
    [*] --> Parado
    Parado --> Contando_A : Iniciar tarefa A
    Contando_A --> Contando_B : Iniciar interrupção B\n(empilha A e salva tempo)
    Contando_B --> Retomada : Concluir B
    Retomada --> Contando_A : Clicar em Retomar A\n(sem disparo automático)
    Contando_A --> Pausado : Pausar / Suspensão Windows / Fechar Dock
    Pausado --> Contando_A : Retomar
    Contando_A --> Parado : Concluir A (Desfazer disponível)
```

A fixação, a ordem da fila, o cronômetro único, a pilha de interrupções e o tempo acumulado permanecem locais no cofre, sem gerar pendências barulhentas no Google Tasks, enquanto título, notas e conclusão continuam seguindo a auditoria normal de tarefas.

## Uso no dia a dia

1. **Abrir o dock:** desbloqueie o cofre e acesse **Configurações → Abrir dock** ou use o menu da bandeja.
2. **Montar a fila:** crie uma tarefa rápida sem prazo (escolhendo a conta Local ou Google) ou fixe uma tarefa existente da agenda, usando as setas para reordenar os itens.
3. **Lidar com interrupções:** iniciar outra tarefa pausa a atual, grava o tempo decorrido e a empilha. Ao concluir a interrupção, o botão **Retomar** permite voltar à tarefa anterior sem religar o cronômetro automaticamente, e **Desfazer** restaura a última conclusão enquanto o contexto não mudar.
4. **Ocultar vs. Fechar:**
   - **Ocultar dock** mantém um indicador flutuante discreto enquanto o cronômetro estiver contando (passe o mouse ou clique para abrir a prévia); se estiver parado, recolhe até você acionar **Mostrar dock** na bandeja.
   - **Fechar dock** pausa e grava o tempo acumulado (pedindo confirmação se estiver contando), exigindo o cofre desbloqueado para reabrir. Bloquear apenas a janela principal ou a sessão do Windows não interrompe uma sessão já autorizada do dock.
5. **Áreas virtuais:** a opção **Mostrar o dock em todas as áreas de trabalho** vem ativada por padrão e pode ser alternada em Configurações ou na bandeja.

![Dock de Foco nas áreas virtuais do Windows 11](../images/focus-dock-desktops.png)

## Checkpoints e recuperação após queda

O serviço usa relógio monotônico e grava checkpoints a cada 15 segundos, além de registrar o tempo ao pausar, trocar de tarefa, concluir ou fechar o dock normalmente. Se houver uma queda inesperada, o dock reabre pausado no último checkpoint confirmado, sem contabilizar o período em que o aplicativo ficou fechado; da mesma forma, a suspensão do Windows pausa o cronômetro e exige retomada manual.

Mesmo que a tarefa seja removida da agenda depois, o tempo já confirmado continua preservado no histórico local.

## Verificação

Execute `dotnet test MeridianDesk.slnx` para rodar `FocusDockTests` (cobrindo interrupções `A → B → C`, retomada por etapas, checkpoints, suspensão, desfazer e fluxos de sessão). Para a conferência visual em múltiplas áreas de trabalho do Windows 11, consulte [Dock em Áreas Virtuais](FOCUS_DOCK_VIRTUAL_DESKTOPS.md).
