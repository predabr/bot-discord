# Discord Giveaway Bot

Bot profissional de sorteios para Discord, feito em .NET 8 puro, sem pacotes externos.

## Recursos

- Slash command `/sorteio` com subcomandos `criar`, `encerrar`, `cancelar`, `reroll`, `listar`, `info`, `participantes`, `prorrogar`, `stats` e `limpar`.
- Botoes para participar, sair e ver participantes.
- Sorteio persistente em `data/giveaways.json`.
- Requisito opcional de cargo.
- Limite opcional de participantes.
- Imagem, cor customizada e patrocinador opcional no embed.
- Sorteio automatico por horario e reroll de ganhadores.
- Protecao para nao mexer em sorteio de outro servidor.
- Estatisticas locais de sorteios do servidor.
- Porta HTTP `PORT` para health check em nuvem: `/`, `/health` e `/status`.
- Docker e Docker Compose prontos para hospedar.

## Criar o bot no Discord

1. Abra o Discord Developer Portal.
2. Crie uma Application.
3. Va em **Bot** e crie/reset o token.
4. Copie:
   - **Token** para `DISCORD_TOKEN`.
   - **Application ID** para `DISCORD_CLIENT_ID`.
   - **Server ID** para `DISCORD_GUILD_ID` se quiser comandos imediatos nesse servidor.

Convite do bot:

```text
https://discord.com/oauth2/authorize?client_id=SEU_CLIENT_ID&permissions=84992&integration_type=0&scope=bot+applications.commands
```

Troque `SEU_CLIENT_ID` pelo Application ID.

Permissoes usadas: View Channel, Send Messages, Embed Links e Read Message History. O comando `/sorteio` fica liberado por padrao para membros com **Gerenciar Servidor**.

## Rodar localmente

Na pasta `DiscordGiveawayBot`, crie um arquivo `.env` baseado em `.env.example`.

Exemplo:

```env
DISCORD_TOKEN=seu_token_aqui
DISCORD_CLIENT_ID=seu_application_id_aqui
DISCORD_GUILD_ID=id_do_seu_servidor_aqui
DATA_PATH=data/giveaways.json
PORT=8080
```

Depois rode:

```powershell
dotnet run
```

Se preferir, tambem pode definir as variaveis direto no terminal.

```powershell
$env:DISCORD_TOKEN="seu_token"
$env:DISCORD_CLIENT_ID="seu_application_id"
$env:DISCORD_GUILD_ID="id_do_servidor"
dotnet run
```

## Comandos

Criar sorteio simples:

```text
/sorteio criar premio:"Nitro" duracao:"2h" ganhadores:1
```

Criar sorteio completo:

```text
/sorteio criar premio:"Nitro" duracao:"2h" ganhadores:1 canal:#sorteios cargo:@Membro limite_participantes:100 cor_hex:"#5865F2" patrocinador:"GameWall" descricao:"Boa sorte!"
```

Outros comandos:

```text
/sorteio listar
/sorteio info id:ID_DO_SORTEIO
/sorteio participantes id:ID_DO_SORTEIO
/sorteio prorrogar id:ID_DO_SORTEIO duracao:"30m"
/sorteio stats
/sorteio encerrar id:ID_DO_SORTEIO
/sorteio cancelar id:ID_DO_SORTEIO
/sorteio reroll id:ID_DO_SORTEIO
/sorteio limpar dias:14
```

Duracoes aceitas: `30s`, `10m`, `2h`, `3d`, `1d2h30m`. Limite: 30 segundos a 30 dias.

A mensagem do sorteio mostra automaticamente:

- quantos participantes entraram;
- lotacao quando houver limite;
- quanto tempo falta para terminar;
- data/hora final do sorteio;
- quantidade de ganhadores configurada;
- imagem, cor e patrocinador quando configurados;
- resultado quando o sorteio encerrar.

## Onde rotear/hospedar

Este bot agora tambem abre uma porta HTTP para plataformas de nuvem conseguirem verificar se ele esta vivo.

Rotas:

```text
GET /
GET /health
GET /status
```

Por padrao ele usa `PORT=8080`. Em nuvem, normalmente a propria plataforma define `PORT`, e o bot respeita esse valor automaticamente.

Importante: o Discord continua usando Gateway/WebSocket de saida. Voce **nao precisa abrir porta no roteador da sua casa**, nao precisa ngrok e nao precisa webhook. A porta HTTP e so para o painel da nuvem enxergar o processo online.

Boas opcoes:

- VPS: mais controle. Use Docker Compose e deixe `restart: unless-stopped`.
- Railway: suba como servico Docker. O arquivo `railway.toml` ja aponta health check em `/health`.
- Render: use Blueprint/Docker com `render.yaml`. Para 24h real, use plano que nao dorme.

## Deploy na Railway

1. Suba a pasta `DiscordGiveawayBot` para um repositorio GitHub.
2. Na Railway, crie um novo projeto usando esse repositorio.
3. Configure as variaveis:

```env
DISCORD_TOKEN=seu_token
DISCORD_CLIENT_ID=seu_application_id
DISCORD_GUILD_ID=id_do_servidor
DATA_PATH=/app/data/giveaways.json
```

4. A Railway usa o `railway.toml` e o Dockerfile.
5. Health check: `/health`.

## Deploy no Render

1. Suba a pasta `DiscordGiveawayBot` para um repositorio GitHub.
2. No Render, crie via Blueprint usando `render.yaml` ou crie um Web Service Docker.
3. Configure as variaveis secretas:

```env
DISCORD_TOKEN=seu_token
DISCORD_CLIENT_ID=seu_application_id
DISCORD_GUILD_ID=id_do_servidor
DATA_PATH=/app/data/giveaways.json
PORT=8080
```

4. Health check path: `/health`.
5. Para sorteios nao sumirem em redeploy, mantenha o disco persistente montado em `/app/data`.

## Deploy em VPS

Para VPS:

```bash
cp .env.example .env
# edite .env com seus dados
docker compose up -d --build
```

Testar health check:

```bash
curl http://localhost:8080/health
curl http://localhost:8080/status
```

Importante: preserve a pasta `data/`. Se a hospedagem apagar disco entre deploys, monte um volume em `/app/data`; senao sorteios ativos podem ser perdidos em redeploys.

## Erros comuns

Se aparecer que `DISCORD_TOKEN` ou `DISCORD_CLIENT_ID` nao foi definido, confira se o arquivo se chama exatamente `.env` e se ele esta dentro da pasta `DiscordGiveawayBot`.

Se aparecer que `DiscordGiveawayBot.exe` esta sendo usado por outro processo, o bot antigo ainda esta aberto. Feche o PowerShell onde ele esta rodando ou finalize o processo no Gerenciador de Tarefas e rode `dotnet run` de novo.

Se os comandos nao aparecem no Discord, defina `DISCORD_GUILD_ID` com o ID do seu servidor e reinicie o bot. Comandos globais podem demorar para aparecer.

## Seguranca

Nunca coloque o token do bot em print, commit publico ou mensagem no Discord. Se vazar, use **Reset Token** no Developer Portal imediatamente.
