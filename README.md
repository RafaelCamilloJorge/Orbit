# Orbit

**[⬇️ Baixar o Orbit.exe](https://github.com/RafaelCamilloJorge/Orbit/releases/latest/download/Orbit.exe)** · Windows 10/11 de 64 bits, sem instalar nada antes. Se o Windows avisar que protegeu o computador, clique em *Mais informações* > *Executar assim mesmo*.

![Orbit](preview.png)

Widget flutuante para Windows que fica na borda da tela e mostra quanto ainda resta dos seus limites de uso (Claude, Codex, ElevenLabs e qualquer outra IA com API), a bateria dos seus aparelhos (iPhone, Apple Watch, Android, fones), a casa inteligente (Smart Life, Home Assistant ou qualquer aparelho por HTTP), a agenda, o clima, as worktrees com o PR de cada branch, e as sessões do Claude e do Codex esperando você. Avisa pelo Windows quando algo pede você. Antes se chamava TokenGauge; na primeira vez que abre, ele copia as configurações e conexões de `%APPDATA%\TokenGauge`.

- Fica grudado na borda da tela (direita ou esquerda), fora da barra de tarefas e do Alt+Tab.
- Fechado: uma órbita por item com a % restante. Passe o mouse para ver os detalhes (sessão de 5h, semana, quando renova).
- Arraste para mover; ele gruda na borda mais próxima. Clique duplo fixa os detalhes abertos.
- Cadeado no topo (ou menu > "Não abrir ao passar o mouse"): trava o widget. Passar o mouse só dá um leve destaque; para abrir, clique uma vez.
- Temperatura de agora na sua cidade (Open-Meteo, sem cadastro). Escolha a cidade em **Configurações > Clima**; sem cidade escolhida, não aparece.
- Botão direito no widget, ou no ícone perto do relógio: atualizar, sempre no topo, iniciar com o Windows, configurações, sair.
- Clique esquerdo no ícone da bandeja mostra ou esconde o widget.

## Rodar

```powershell
dotnet run -c Release
```

Ou gere o executável:

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

e abra `publish\Orbit.exe`. Para ver só o visual com dados falsos: `Orbit.exe --demo`.

### Distribuir para outras pessoas

```powershell
dotnet publish -c Release -p:PublishProfile=Distribuir
```

gera `dist\Orbit.exe`, um arquivo só que já leva o .NET junto: roda em qualquer Windows 10/11 de 64 bits sem instalar nada antes.

- **Instalar:** na primeira abertura, a tela de **boas-vindas** oferece **Instalar o Orbit** (também em **Configurações > Geral**, ou `Orbit.exe --install`). Ele se copia para `%LOCALAPPDATA%\Programs\Orbit`, cria o atalho no Menu Iniciar e aparece em **Aplicativos instalados** do Windows, com desinstalar. Não precisa de administrador.
- **Desinstalar:** pelo Windows, ou `Orbit.exe --uninstall`. Ele pergunta se apaga também as configurações e conexões.
- **Boas-vindas:** na primeira execução abre um guia com o que dá para conectar. Claude e Codex só entram sozinhos quando o login deles existe no PC.
- **Idioma:** português ou inglês, em **Configurações > Geral > Idioma** (vale ao reabrir), ou `--lang en`.

## De onde vêm os números

| Serviço | Fonte |
|---|---|
| Claude | O login do Claude Code em `~/.claude/.credentials.json`, consultando o mesmo endpoint de uso que o `/usage` usa. Mostra a sessão de 5h e a semana. O token só é lido, nunca renovado ou alterado. Se expirar, é só abrir o Claude Code. |
| Codex | O login do Codex em `~/.codex/auth.json` (endpoint de uso do ChatGPT). Se falhar, usa o último limite que o próprio Codex gravou em `~/.codex/sessions/`. |
| ElevenLabs | API oficial `/v1/user/subscription`. Precisa de uma API key com permissão `user_read`. |

Os endpoints do Claude e do Codex não são APIs públicas documentadas. Se mudarem, o widget mostra o erro naquele serviço e os outros continuam funcionando.

O último valor de cada serviço fica salvo em `%APPDATA%\Orbit\usage-cache.json`, então os anéis já abrem com números. O Claude é consultado no máximo a cada 5 min (os outros, a cada 1 min), não importa quantas vezes você passe o mouse. Se um serviço responder "muitas consultas" (HTTP 429), o Orbit mantém o último número, mostra quando vai tentar de novo e espera o tempo pedido pelo servidor (ou 10, 20, até 30 min).

## Previsão: vai acabar antes de renovar?

Na linha de cada limite em %, o Orbit compara o ritmo de uso com o tempo que falta para renovar. Quando, nesse ritmo, o limite acaba antes, o tempo de renovação vira **"acaba em ~40 min"** em âmbar (no tooltip: a que horas acaba e a que horas renova). Sem risco, nada muda.

- **Ritmo da janela:** usado até agora ÷ tempo que já passou. Funciona desde a primeira leitura, mas só depois de 10% da janela (antes disso a conta oscila demais).
- **Ritmo recente:** quando há histórico, vale o uso dos últimos 45 min (janelas de até 6 h, como a sessão de 5 h, que é usada em rajadas) ou das últimas 24 h (a semana). Precisa de pelo menos 3 leituras em 10 min e 2 pontos de variação; sem uso recente, não prevê nada. O histórico fica em `%APPDATA%\Orbit\usage-history.json` (30 dias).
- Na linha de órbita, uma **marca vazada** mostra onde o ponto estaria se o uso fosse igual ao longo da janela. Ponto à esquerda da marca = gastando mais rápido que a janela renova.
- É uma estimativa: sempre arredondada ("~40 min", "~2h", "~4d").

## Avisos do Windows

Notificações quando algo pede você. Cada aviso aparece **uma vez, quando a situação muda** (a bateria cruzou 30%, o agente fez uma pergunta nova), nunca porque ela continua igual. O estado fica salvo em `%APPDATA%\Orbit\notify-state.json`, então reabrir o Orbit não repete nada; na primeira vez ele só registra como as coisas estão.

| Aviso | Padrão |
|---|---|
| Claude/Codex fez uma pergunta ou pede permissão | ligado |
| Claude/Codex terminou (1 min depois, e só se você não foi olhar) | ligado |
| Limite com 20% e com 5% restantes | ligado |
| Limite vai acabar antes de renovar | ligado |
| Limite renovou (só se tinha ficado abaixo de 20%) | ligado |
| Bateria com 30% e com 15%, sem carregar | ligado |
| Bateria carregada | desligado |
| Compromisso em 5 min | ligado |
| Conflito de agenda novo | desligado |
| Verificações do PR falharam, PR aprovado | ligado |
| Conexão pede para entrar de novo (Apple) | ligado |

- **Clique no aviso** (ou em **Abrir**) leva ao lugar: a sessão do agente, o PR no navegador, a página de conexões ou o widget aberto.
- Vários agentes ao mesmo tempo viram um aviso só ("3 sessões esperando você").
- **Silêncio:** das 22:00 às 07:00 e durante compromissos da agenda, por padrão. O que acontece no silêncio não aparece depois. O "Não incomodar" do Windows também vale.
- Tudo isso em **Configurações > Avisos**, com um botão **Testar**. Os avisos são notificações normais do Windows (o Orbit se registra em `HKCU\Software\Classes\AppUserModelId\Orbit.Widget`); dá para desligar também em **Configurações do Windows > Sistema > Notificações**. Se o Windows não aceitar notificações do Orbit, ele usa o balão do ícone da bandeja.

## Agendas do Outlook (uma ou várias empresas)

O widget lê o **link ICS publicado** de cada agenda. Não pede login nem aprovação do TI, e dá para conectar quantas contas quiser. Ele junta tudo, mostra os próximos compromissos e destaca em laranja quando dois se sobrepõem (mostrando os dois).

1. No Outlook na web de cada empresa: **Configurações > Calendário > Calendários compartilhados > Publicar um calendário**.
2. Escolha o **Calendário** e **"Pode exibir títulos e locais"** (ou todos os detalhes) e clique em **Publicar**. Com "só quando estou ocupado" funciona também, mas os títulos aparecem como "Ocupado".
3. Copie o **link ICS**.
4. No widget: menu > **Agendas do Outlook…**, dê um nome (ex.: o nome da empresa), cole o link e clique em **Testar e adicionar**. Repita para a outra empresa.

Bom saber:

- Se a opção "Publicar um calendário" não existir, o TI da empresa bloqueou a publicação.
- Quem tiver o link vê a agenda, então ele fica criptografado (DPAPI) em `%APPDATA%\Orbit\calendars.json`. Para invalidar um link, despublique no Outlook.
- O widget busca as agendas a cada 10 minutos (e ao passar o mouse, no máximo a cada 3). A Microsoft não diz com que frequência atualiza o arquivo publicado, então um compromisso recém-criado pode demorar um pouco para aparecer.
- Fechado, o anel da agenda mostra quanto falta: ele enche na última hora antes do compromisso e, durante, mostra quanto já passou. Um "!" no acento indica conflito.
- Eventos de dia inteiro (feriados, férias) não aparecem. Compromissos marcados como "livre" aparecem, mas não contam como conflito.

## Casa inteligente

A seção **Casa** mostra vários aparelhos, de várias fontes, cada um com o controle que ele tem: ligar e desligar, temperatura (sensores e ar) e brilho (lâmpadas). Conecte em **Configurações > Conexões > Casa**.

| Fonte | Para quê | Como |
|---|---|---|
| **Smart Life (Tuya)** | Ar, tomadas, interruptores, lâmpadas e ventiladores do app Smart Life | Projeto na plataforma da Tuya (abaixo) |
| **Home Assistant** | A ponte para o resto: Xiaomi, Google, Alexa, Zigbee… Liga e desliga `switch`, `light`, `fan`, `climate`, e lê `sensor` | Endereço (ex.: `http://homeassistant.local:8123`) e um **token de acesso de longa duração** (no Home Assistant: seu perfil > Segurança) |
| **Aparelho por HTTP** | Shelly, Tasmota, ESPHome, webhooks | Endereço para ligar, para desligar e, se quiser, o do estado com o campo do JSON |

Em todas: **Testar**, marcar os aparelhos que aparecem no widget, salvar. Buscar e escolher não liga nem desliga nada.

### Smart Life (Tuya)

O Smart Life usa a nuvem da Tuya, então o widget controla pela API oficial dela. Funciona com ar Wi-Fi, com ar em um controle infravermelho (IR), com tomadas, interruptores, lâmpadas e ventiladores.

1. Crie uma conta em [platform.tuya.com](https://platform.tuya.com/) e vá em **Cloud > Create Cloud Project**. Em **Development Method**, escolha **Smart Home**. No data center, comece por **Western America**. Contas mais novas do Brasil podem estar em **Eastern America**.
2. Autorize os serviços sugeridos, incluindo o **IoT Core**. Se o ar usa infravermelho, autorize também o **IR Control Hub Open Service** (aba **Service API > Go to Authorize**).
3. No projeto, abra **Devices > Link Tuya App Account > Add App Account** e escaneie o QR code com o app Smart Life. Escolha **Automatic Link** e a permissão **Read, Write, and Manage**.
4. Copie o **Access ID** e o **Access Secret** do projeto.
5. Em **Configurações > Conexões > Smart Life (Tuya) > Conectar…**, cole os dois, clique em **Testar** e marque os aparelhos.

Bom saber:

- O Access Secret é criptografado pelo Windows (DPAPI) e fica em `%APPDATA%\Orbit\secrets.json`. Só o seu usuário, neste PC, consegue ler. Remover a conexão apaga o segredo.
- O infravermelho só envia, não recebe resposta. Por isso o widget mostra o **último comando** enviado pela nuvem. Se alguém usar o controle físico, ele não fica sabendo; use **Ligar** ou **Desligar**, que sempre mandam o comando exato.
- O plano grátis da Tuya tem cota mensal. O widget consulta o estado a cada 10 minutos, e ao passar o mouse no máximo uma vez por minuto. O teste grátis do IoT Core pode vencer e precisar ser renovado no site.

## Baterias

A seção **Baterias** junta aparelhos de várias fontes, cada um com a idade da leitura ("há 47 min"). Conecte em **Configurações > Conexões > Baterias**.

| Fonte | Cobre | O que você faz |
|---|---|---|
| **iCloud (Buscar)** | iPhone, Apple Watch, iPad, Mac | Login Apple (abaixo) |
| **Bluetooth do PC** | Fones, mouse, teclado, controle pareados com este PC | Nada: aparecem sozinhos (só os que informam a bateria ao Windows) |
| **Home Assistant** | Qualquer celular com o app do Home Assistant, sensores Zigbee | A mesma conexão da Casa; marque as baterias |
| **Celular pela rede** | Android (Tasker, MacroDroid), iPhone (Atalhos) | Uma automação no celular que manda a bateria para o PC |

### Celular pela rede (Android e outros)

Desligado até você adicionar um aparelho. Ao adicionar, o Orbit mostra um **link com um código aleatório** daquele aparelho (`http://<ip-do-pc>:47800/bateria/<código>`). No celular, crie uma automação que faça um `POST` nesse link com `{"level": 80, "charging": false}`, por exemplo a cada 30 min e ao conectar o carregador.

- Só funciona com o celular e o PC **na mesma rede**. Na primeira vez, o Windows pede para liberar o Orbit no firewall (rede privada).
- O Orbit só aceita `POST` com o código certo e um JSON pequeno; ignora o resto. O código fica no cofre de segredos, e as leituras ficam em `received-batteries.json` guardadas por um hash do código, nunca o código em si.
- Remover o aparelho invalida o código.

### iPhone e Apple Watch (iCloud)

O widget lê a bateria pelo **Buscar** do iCloud, o mesmo de icloud.com/find. Esse acesso **não é oficial**: é o que o próprio site usa (o mesmo caminho da biblioteca pyicloud), e pode parar de funcionar se a Apple mudar algo.

1. Em **Configurações > Conexões > iCloud (Buscar) > Conectar…** (ou no menu do widget).
2. Entre com o Apple ID e a senha.
3. Quando a Apple pedir o código de 6 dígitos, use o código que aparecer no iPhone ou no Apple Watch, ou clique em **Enviar SMS**.
4. Marque os aparelhos que quer ver (iPhone e Apple Watch já vêm marcados) e clique em **Mostrar no widget**.

Bom saber:

- **A senha não é salva.** O que fica guardado é a sessão (Apple ID, tokens e cookies), criptografada pelo Windows (DPAPI) em `%APPDATA%\Orbit\secrets.json`. Remover a conexão iCloud apaga a sessão.
- A sessão dura o quanto a Apple permitir (costuma ser algumas semanas). Quando vencer, aparece **Reconectar conta Apple** no widget; aí é senha e, talvez, o código de novo.
- O widget consulta a cada 5 minutos, e ao passar o mouse no máximo a cada 2 minutos. A bateria é a última que o aparelho informou à Apple, então pode ter alguns minutos de atraso.
- Só os aparelhos da sua própria conta aparecem (sem os da família).

## Dev: Claude/Codex esperando e worktrees

- **Claude e Codex esperando você.** O Orbit lê, só para leitura, os registros de sessão que o Claude Code (`~/.claude/projects`) e o Codex (`~/.codex/sessions`) já gravam. Uma sessão aparece como **fez uma pergunta / pedindo permissão** ou **terminou** (esperando a sua resposta) ou **trabalhando**. Fechado, a órbita `{}` mostra quantas estão esperando, com um contador e um ponto girando em volta; aberto, o glifo do cabeçalho ganha esse ponto girando. Uma sessão que **terminou** some sozinha quando você abre o app onde ela roda (o app do Claude, o Codex, o terminal ou o VS Code) e deixa ele na frente por 1,5 s: o Orbit entende que você viu. Isso vale só para as que já tinham terminado quando você abriu o app; perguntas e pedidos de permissão continuam até você responder. Sessões terminadas também somem depois de `finishedHours` horas. A **lixeira** (aparece ao passar o mouse na sessão, no lugar do horário) ou **Limpar avisos** (aparece ao passar o mouse na seção Dev) tira o aviso, que só volta quando aquela conversa tiver uma resposta nova da IA. "Terminou" quer dizer que a IA acabou de responder e a vez é sua; por isso, depois que você responde e ela termina de novo, o aviso reaparece. Nenhuma configuração do Claude ou do Codex é alterada.
- **Clique numa sessão** traz para a frente a janela onde ela roda: o VS Code daquela pasta, o app do Claude ou do Codex, ou o terminal. Se não achar a janela, aparece um menu com **Abrir pasta**, **Abrir no VS Code** e **Copiar comando para retomar** (`claude --resume <id>` ou `codex resume <id>`, já com o `cd` para a pasta). O botão direito mostra esse menu sempre, com **Tirar o aviso**. O Orbit nunca abre uma sessão nova sozinho.
- **Worktrees.** Para cada pasta em `repos`, o Orbit roda `git worktree list` e mostra cada worktree com a branch, quantas alterações não commitadas tem e quantos commits à frente (↑). Clique para abrir a pasta.
- **PR de cada branch.** Para worktrees com branch publicada, o Orbit procura o pull request pela ferramenta oficial do serviço, que já tem o seu login (ele não guarda outro token): **GitHub** com `gh`, **Azure DevOps** com `az` (extensão `azure-devops`), **GitLab** com `glab`. Aparece o número e um ponto: cinza rascunho, branco aberto, verde aprovado, âmbar mudanças pedidas, vermelho verificações falhando; com as verificações rodando, o ponto gira. Clique no número para abrir o PR. Só leitura: nunca cria, aprova ou altera PR. Consulta a cada 5 min e, ao abrir o widget, no máximo uma vez por minuto. Sem a ferramenta instalada ou logada, a worktree aparece como antes, sem erro. O formato do `gh` foi conferido com uma resposta real; os do `az` e do `glab` seguem a documentação e não foram testados com uma conta.

```json
"dev": { "repos": [ "C:\\code\\MeuApp" ], "agents": true, "finishedHours": 3 }
```

## Visual

### Layouts

Em **Configurações > Aparência**, com uma miniatura de cada um. A troca vale na hora; fechado, o widget é igual em todos.

- **Órbita** (padrão): linha fina com um ponto no valor e o glifo de órbitas no cabeçalho.
- **Lista:** uma linha por item, só o valor à direita. O mais denso.
- **Bento:** cartões em grade, com número grande e uma mini-órbita.
- **Sistema:** o glifo de órbitas grande no topo, uma órbita por item, e uma legenda curta.
- **Console:** tudo em Geist Mono, alinhado em colunas, com barras de caracteres.

Também na Aparência: **cores** por item ou monocromático (só âmbar e vermelho nos avisos), **densidade** confortável ou compacta, e **vidro** ou sólido. No config.json: `"layout"`, `"style": { "color": "hue" | "mono", "density": "comfortable" | "compact" }`.

- **Uma cor por item.** O texto fica em tons de branco e cada órbita tem a cor do seu item: Claude coral, Codex menta, ElevenLabs lavanda, iPhone azul, Apple Watch rosa e o ar ciano quando ligado. Dois avisos passam por cima dessa cor: o âmbar (`#F2C14E`) com 20% ou menos de limite, 30% ou menos de bateria, uma sessão esperando você ou um conflito na agenda; o vermelho (`#FF6B6B`) com 5% ou menos de limite, 15% ou menos de bateria, ou num erro.
- **Todas as % são o que resta**, em todos os serviços.
- **Órbita como assinatura.** Aberto, cada limite e bateria é uma linha fina com um ponto no valor (sem barra cheia). No cabeçalho, o glifo tem uma órbita por serviço de IA, com o ponto no ângulo da % restante. Fechado, cada item é uma órbita fina com o ponto no valor.
- **Fontes:** [Geist e Geist Mono](https://github.com/vercel/geist-font) (licença OFL, em `Fonts\`), embutidas no programa. Números (%, tempos, tickets) em Geist Mono, para não "dançarem" ao atualizar. Cinco estilos de texto, definidos em `App.xaml`: `TextTitle`, `TextBody`, `TextMeta`, `TextValue` e `TextValueMeta`.
- **Cabeçalho:** só fixar e o menu (⋯). Atualizar, travar e configurações estão no menu.
- **Worktrees sem branch e sem alterações** ficam juntas em "+N sem branch"; clique para mostrar.

## Esconder na borda (como uma dock)

Desligado por padrão. Ligue em **Configurações > Geral > Esconder na borda da tela**, no menu (**Esconder na borda da tela**) ou com `"autoHide": true` no config.json.

- Sem o mouse em cima, o widget se recolhe quase na hora (0,25 s) numa alça pequena de vidro (16 × 44 px, com um tracinho no meio) encostada na borda da tela, na altura em que o widget fica. O conteúdo some e desliza para trás da borda enquanto ele se recolhe.
- Encoste o mouse na alça (cerca de 0,1 s, para não abrir quando você só passa para o outro monitor) e ele volta deslizando. Depois funciona como sempre: abre ao passar o mouse, ou com um clique se a trava estiver ligada.
- Ele encolhe em vez de sair da tela, então não invade um monitor que esteja do lado daquela borda.
- Com "Manter os detalhes sempre abertos" ligado, ele nunca se esconde.

## Vidro (Liquid Glass)

`"glass": "liquid"` desfoca de verdade o que está atrás do widget (o próprio Windows faz o desfoque, ao vivo) e pinta por cima só uma tinta escura e a borda com efeito de lente. Ao abrir, o vidro cresce a partir da borda da tela com efeito de mola, e cada seção aparece em seguida; ao fechar, ele se recolhe em volta das órbitas. O Windows 11 só recorta esse desfoque com os cantos nativos dele (8 px), por isso o cartão usa esse raio. `"glass": "solid"` volta ao cartão opaco.

## Ícone

O ícone do programa (`Assets\Orbit.ico`) é o logo, o anel laranja e verde, num quadrado de vidro escuro, em todos os tamanhos que o Windows usa (16 a 256 px). Ele é gerado por `Assets\make-icon.ps1`. Se o logo mudar, rode esse script de novo e publique.

## Configuração

Quase tudo dá para ajustar na tela de **Configurações**: engrenagem no topo do widget aberto, ou menu > **Configurações…**. Cada mudança vale na hora, sem botão de salvar. As páginas são:

- **Geral:** iniciar com o Windows, abrir ao passar o mouse, manter aberto, **esconder na borda**, sempre na frente, **posição na tela** (direita, esquerda ou em cima: em cima, os anéis ficam em fileira e o painel abre para baixo; dá para arrastar até qualquer uma das três bordas), **ordem das seções** (Limites, Dev, Baterias, Agenda, Casa), vidro ou sólido, intervalo de atualização. No config.json, a ordem fica em `"sections"`.
- **Aparência:** layout, cores, densidade e vidro.
- **Conexões:** tudo o que traz dados, em três grupos (Limites de IA, Baterias, Casa). Cada conexão pode ser ligada, desligada, editada ou removida, e os limites mudam de ordem com ↑↓. Em **Adicionar** ficam todos os conectores: Claude, Codex, ElevenLabs, **Outra IA** (catálogo ou qualquer API JSON), Smart Life, Home Assistant, Aparelho por HTTP, Bluetooth do PC, Celular pela rede e iCloud. O formulário é o mesmo para todos: preencher, **Testar**, escolher os aparelhos quando houver, salvar.
- **Clima:** ligar e desligar e buscar outra cidade pelo nome.
- **Agenda:** ver as agendas, adicionar e remover.
- **Dev:** aviso do Claude/Codex, por quanto tempo mostrar sessões terminadas e a lista de repositórios das worktrees.
- **Avisos:** quais notificações do Windows aparecem, os limites, a antecedência da agenda e o silêncio.
- **Avançado:** abrir o config.json, a pasta de configuração e o registro de erros.

`Orbit.exe --settings dev` abre direto numa página (`geral`, `aparencia`, `conexoes`, `clima`, `agenda`, `dev`, `avisos`, `sobre`).

O arquivo por trás fica em `%APPDATA%\Orbit\config.json`. Dá para editar à mão também; quando você salva, o widget recarrega sozinho.

Desde a versão 2 do arquivo, o que traz dados fica em duas listas: `connections` diz **de onde** vêm os dados e `items` diz **o que aparece**, em que seção e em que ordem.

```json
{
  "configVersion": 2,
  "connections": [
    { "id": "claude", "connector": "claude" },
    { "id": "tuya", "connector": "tuya", "name": "Smart Life", "settings": { "accessId": "…", "endpoint": "…" } }
  ],
  "items": [
    { "connection": "claude", "section": "limits" },
    { "connection": "tuya", "device": "…", "section": "home", "name": "Ar quarto" }
  ]
}
```

- **Segredos nunca ficam no config.json.** Chaves de API, Access Secret, cabeçalhos do serviço personalizado e a sessão do iCloud ficam em `%APPDATA%\Orbit\secrets.json`, criptografados pelo Windows (DPAPI): só o seu usuário, neste PC, consegue ler.
- Cada conexão aceita `name`, `enabled` e `accent` (a cor da órbita, ex.: `"#E8906E"`; vazio usa a cor padrão do conector). Itens sem cor recebem uma de uma paleta de tons pastéis, sempre a mesma para o mesmo item.
- Os avisos ficam em `"notifications"` (veja **Avisos do Windows**).
- **Atualizando de uma versão antiga:** na primeira abertura o Orbit converte sozinho a lista `providers`, o `smartlife.json` e o `icloud.json`, sem pedir login de novo. Os arquivos antigos ficam copiados em `%APPDATA%\Orbit\backup-v1`. A chave do ElevenLabs que ficava em texto puro sai do config.json, mas continua na cópia `backup-v1\config.json`; apague essa pasta quando quiser.

### Outras IAs (catálogo ou qualquer API)

Em **Configurações > Conexões > Outra IA > Conectar…** abre o assistente **Adicionar IA**:

- **Serviços prontos:** escolha na lista e cole a chave.
  - **OpenRouter:** limite da chave e gasto do mês, com uma chave comum.
  - **OpenRouter (créditos da conta):** precisa de uma chave de gerenciamento.
  - **DeepSeek** e **Kimi (Moonshot):** saldo da conta.
  - **Anthropic API** e **OpenAI API:** gasto da organização no mês. Precisam de chave de administrador. O da Anthropic usa um endpoint em beta, e o endereço do da OpenAI não pôde ser conferido por inteiro na documentação.
- **Outro serviço (API JSON):** endereço, cabeçalhos e um ou mais **valores mostrados**. **Testar** mostra a resposta da API à direita; clique num campo para usar o caminho dele.

Cada valor pode ser:

| Tipo | Mostra | Órbita |
|---|---|---|
| Porcentagem de um limite | % que resta | sempre |
| Saldo em dinheiro | "US$ 12,40" | só com um saldo cheio informado ou um caminho de limite |
| Gasto em dinheiro | "US$ 61,20" | só com um orçamento |
| Número | "1,2 mil" | só com um caminho de limite |

Os caminhos aceitam `a.b[0].c` e `[*]`, que soma todos os itens de uma lista (`data[*].cost.amount`). No endereço e nos cabeçalhos valem `${secret:apiKey}`, `${env:NOME}`, `${monthStartUnix}` e `${monthStartIso}` (início do mês, para "gasto desde o dia 1").

O catálogo fica em `Providers/catalog.json`; uma receita nova ali aparece na lista sem programar nada.

### Testes

```powershell
dotnet run -c Release --project Tests
```

Roda as verificações das receitas de IA, da casa, das baterias, dos avisos e dos PRs com respostas simuladas (nada é enviado a nenhum serviço), mais uma leitura real, só de leitura, do Bluetooth deste PC e do `gh`. `dotnet run --project Tests -- avisos` roda só um grupo.

### Conectar com código

1. Crie uma classe que herda de `ProviderBase` em `Providers/Providers.cs` e implemente `FetchAsync`, devolvendo um `UsageSnapshot` com uma ou mais `UsageWindow` (rótulo, % usada, quando renova).
2. Ou, se for só ler um JSON, acrescente uma receita em `Providers/catalog.json`.
3. Registre um conector em `ConnectorRegistry.All` (`Connectors/Connectors.cs`). Para um limite de IA basta um `UsageConnector` com os campos que o formulário deve pedir; os marcados como segredo vão para o `secrets.json`.
