using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

DotEnv.Load();
BotConfig config = BotConfig.FromEnvironment();
if (!config.TryValidate(out List<string> configErrors))
{
    Console.Error.WriteLine("Configuracao incompleta:");
    foreach (string error in configErrors)
    {
        Console.Error.WriteLine($"- {error}");
    }

    Console.Error.WriteLine();
    Console.Error.WriteLine("Defina DISCORD_TOKEN e DISCORD_CLIENT_ID antes de iniciar o bot.");
    return 1;
}

using CancellationTokenSource shutdown = new();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

DiscordApi api = new(config.Token);
GiveawayStore store = await GiveawayStore.LoadAsync(config.DataPath, shutdown.Token);
GiveawayService giveaways = new(api, store);
CloudHealthServer healthServer = new(config.Port);
Task healthTask = healthServer.RunAsync(shutdown.Token);

Console.WriteLine("Registrando slash commands...");
await api.RegisterCommandsAsync(config.ClientId, config.GuildId, shutdown.Token);
Console.WriteLine(config.GuildId is null
    ? "Slash commands globais registrados. O Discord pode levar ate 1 hora para propagar."
    : $"Slash commands registrados no servidor {config.GuildId}.");

GiveawayScheduler scheduler = new(giveaways, TimeSpan.FromSeconds(15));
Task schedulerTask = scheduler.RunAsync(shutdown.Token);

DiscordGateway gateway = new(config.Token, api, giveaways);
try
{
    await gateway.RunAsync(shutdown.Token);
}
finally
{
    shutdown.Cancel();
}

try
{
    await schedulerTask;
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
}

try
{
    await healthTask;
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
}

return 0;

internal sealed class BotConfig
{
    public required string Token { get; init; }
    public required string ClientId { get; init; }
    public string? GuildId { get; init; }
    public string DataPath { get; init; } = Path.Combine("data", "giveaways.json");
    public string? PortRaw { get; init; }
    public int Port => int.TryParse(PortRaw, out int parsed) ? parsed : 8080;

    public static BotConfig FromEnvironment()
    {
        string? portRaw = EmptyToNull(Environment.GetEnvironmentVariable("PORT")?.Trim())
            ?? EmptyToNull(Environment.GetEnvironmentVariable("HEALTH_PORT")?.Trim());

        return new BotConfig
        {
            Token = Environment.GetEnvironmentVariable("DISCORD_TOKEN")?.Trim() ?? string.Empty,
            ClientId = Environment.GetEnvironmentVariable("DISCORD_CLIENT_ID")?.Trim() ?? string.Empty,
            GuildId = EmptyToNull(Environment.GetEnvironmentVariable("DISCORD_GUILD_ID")?.Trim()),
            PortRaw = portRaw,
            DataPath = Environment.GetEnvironmentVariable("DATA_PATH")?.Trim() is { Length: > 0 } dataPath
                ? dataPath
                : Path.Combine("data", "giveaways.json")
        };
    }

    public bool TryValidate(out List<string> errors)
    {
        errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Token))
        {
            errors.Add("DISCORD_TOKEN nao foi definido.");
        }

        if (string.IsNullOrWhiteSpace(ClientId))
        {
            errors.Add("DISCORD_CLIENT_ID nao foi definido.");
        }
        else if (!IsSnowflake(ClientId))
        {
            errors.Add("DISCORD_CLIENT_ID precisa ser o Application ID numerico do Discord.");
        }

        if (!string.IsNullOrWhiteSpace(GuildId) && !IsSnowflake(GuildId))
        {
            errors.Add("DISCORD_GUILD_ID precisa ser um ID numerico do Discord.");
        }

        if (!string.IsNullOrWhiteSpace(PortRaw) && (!int.TryParse(PortRaw, out int port) || port is < 1 or > 65535))
        {
            errors.Add("PORT/HEALTH_PORT precisa ser um numero entre 1 e 65535.");
        }

        return errors.Count == 0;
    }

    private static string? EmptyToNull(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static bool IsSnowflake(string value)
    {
        return value.All(char.IsDigit) && value.Length is >= 17 and <= 20;
    }
}

internal static class DotEnv
{
    public static void Load()
    {
        foreach (string path in CandidatePaths().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(path))
            {
                LoadFile(path);
                Log.Info($"Configuracao carregada de {path}.");
                return;
            }
        }
    }

    private static IEnumerable<string> CandidatePaths()
    {
        yield return Path.Combine(Directory.GetCurrentDirectory(), ".env");
        yield return Path.Combine(AppContext.BaseDirectory, ".env");

        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        for (int i = 0; i < 5 && directory is not null; i++)
        {
            yield return Path.Combine(directory.FullName, ".env");
            directory = directory.Parent;
        }
    }

    private static void LoadFile(string path)
    {
        foreach (string rawLine in File.ReadAllLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            int separatorIndex = line.IndexOf('=', StringComparison.Ordinal);
            if (separatorIndex <= 0)
            {
                continue;
            }

            string key = line[..separatorIndex].Trim();
            string value = line[(separatorIndex + 1)..].Trim().Trim('"');
            if (Environment.GetEnvironmentVariable(key) is null)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }
}

internal sealed class CloudHealthServer
{
    private static readonly DateTimeOffset StartedAtUtc = DateTimeOffset.UtcNow;
    private readonly int _port;

    public CloudHealthServer(int port)
    {
        _port = port;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        TcpListener listener = new(IPAddress.Any, _port);
        listener.Start();
        Log.Info($"Health check HTTP online em 0.0.0.0:{_port}. Rotas: /, /health, /status");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
                _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        await using NetworkStream stream = client.GetStream();
        using StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true);

        string? requestLine = await reader.ReadLineAsync(cancellationToken);
        if (requestLine is null)
        {
            return;
        }

        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken)))
        {
        }

        string path = ParsePath(requestLine);
        HttpResponse response = path switch
        {
            "/" => HttpResponse.Json(HttpStatusCode.OK, new
            {
                service = "discord-giveaway-bot",
                ok = true,
                health = "/health",
                status = "/status"
            }),
            "/health" => HttpResponse.Text(HttpStatusCode.OK, "ok\n"),
            "/status" => HttpResponse.Json(HttpStatusCode.OK, new
            {
                service = "discord-giveaway-bot",
                ok = true,
                started_at_utc = StartedAtUtc.ToString("O"),
                uptime_seconds = (long)(DateTimeOffset.UtcNow - StartedAtUtc).TotalSeconds
            }),
            _ => HttpResponse.Text(HttpStatusCode.NotFound, "not found\n")
        };

        byte[] payload = Encoding.UTF8.GetBytes(response.Body);
        string headers = string.Join("\r\n", new[]
        {
            $"HTTP/1.1 {(int)response.StatusCode} {response.ReasonPhrase}",
            $"Content-Type: {response.ContentType}",
            $"Content-Length: {payload.Length}",
            "Cache-Control: no-store",
            "Connection: close",
            string.Empty,
            string.Empty
        });

        byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
    }

    private static string ParsePath(string requestLine)
    {
        string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return "/";
        }

        return parts[1].Split('?', 2)[0];
    }
}

internal sealed record HttpResponse(HttpStatusCode StatusCode, string ContentType, string Body)
{
    public string ReasonPhrase => StatusCode switch
    {
        HttpStatusCode.OK => "OK",
        HttpStatusCode.NotFound => "Not Found",
        _ => StatusCode.ToString()
    };

    public static HttpResponse Text(HttpStatusCode statusCode, string body)
    {
        return new HttpResponse(statusCode, "text/plain; charset=utf-8", body);
    }

    public static HttpResponse Json(HttpStatusCode statusCode, object body)
    {
        return new HttpResponse(statusCode, "application/json; charset=utf-8", JsonSerializer.Serialize(body, DiscordApi.JsonOptions));
    }
}

internal sealed class DiscordGateway
{
    private readonly string _token;
    private readonly DiscordApi _api;
    private readonly GiveawayService _giveaways;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private long? _lastSequence;
    private CancellationTokenSource? _heartbeatCancellation;

    public DiscordGateway(string token, DiscordApi api, GiveawayService giveaways)
    {
        _token = token;
        _api = api;
        _giveaways = giveaways;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ConnectAndListenAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Log.Error("Gateway caiu; tentando reconectar em 5s.", exception);
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
    }

    private async Task ConnectAndListenAsync(CancellationToken cancellationToken)
    {
        string gatewayUrl = await _api.GetGatewayUrlAsync(cancellationToken);
        string separator = gatewayUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        Uri uri = new($"{gatewayUrl}{separator}v=10&encoding=json");

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(uri, cancellationToken);
        Log.Info("Conectado ao Gateway do Discord.");

        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                string? message = await ReceiveTextAsync(socket, cancellationToken);
                if (message is null)
                {
                    break;
                }

                await HandleGatewayPayloadAsync(socket, message, cancellationToken);
            }
        }
        finally
        {
            _heartbeatCancellation?.Cancel();
            _heartbeatCancellation?.Dispose();
            _heartbeatCancellation = null;
        }
    }

    private async Task HandleGatewayPayloadAsync(ClientWebSocket socket, string json, CancellationToken cancellationToken)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        int opCode = root.GetProperty("op").GetInt32();

        if (root.TryGetProperty("s", out JsonElement sequence) && sequence.ValueKind != JsonValueKind.Null)
        {
            _lastSequence = sequence.GetInt64();
        }

        switch (opCode)
        {
            case 0:
                await HandleDispatchAsync(root, cancellationToken);
                break;
            case 7:
                throw new InvalidOperationException("Discord solicitou reconnect.");
            case 9:
                throw new InvalidOperationException("Sessao invalida no Gateway.");
            case 10:
                int interval = root.GetProperty("d").GetProperty("heartbeat_interval").GetInt32();
                StartHeartbeat(socket, TimeSpan.FromMilliseconds(interval), cancellationToken);
                await SendIdentifyAsync(socket, cancellationToken);
                break;
            case 11:
                break;
            default:
                Log.Info($"Gateway op {opCode} recebido.");
                break;
        }
    }

    private async Task HandleDispatchAsync(JsonElement root, CancellationToken cancellationToken)
    {
        string? eventName = root.GetProperty("t").GetString();
        JsonElement data = root.GetProperty("d");

        if (eventName == "READY")
        {
            string botName = data.GetProperty("user").GetProperty("username").GetString() ?? "bot";
            Log.Info($"Logado como {botName}.");
            return;
        }

        if (eventName == "INTERACTION_CREATE")
        {
            await _giveaways.HandleInteractionAsync(data, cancellationToken);
        }
    }

    private void StartHeartbeat(ClientWebSocket socket, TimeSpan interval, CancellationToken parentToken)
    {
        _heartbeatCancellation?.Cancel();
        _heartbeatCancellation?.Dispose();
        _heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        CancellationToken token = _heartbeatCancellation.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await SendHeartbeatAsync(socket, token);
                using PeriodicTimer timer = new(interval);
                while (await timer.WaitForNextTickAsync(token))
                {
                    await SendHeartbeatAsync(socket, token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                Log.Error("Falha no heartbeat do Gateway.", exception);
            }
        }, CancellationToken.None);
    }

    private Task SendHeartbeatAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        return SendGatewayPayloadAsync(socket, new Dictionary<string, object?>
        {
            ["op"] = 1,
            ["d"] = _lastSequence
        }, cancellationToken);
    }

    private Task SendIdentifyAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        return SendGatewayPayloadAsync(socket, new Dictionary<string, object?>
        {
            ["op"] = 2,
            ["d"] = new Dictionary<string, object?>
            {
                ["token"] = _token,
                ["intents"] = 1,
                ["properties"] = new Dictionary<string, string>
                {
                    ["$os"] = Environment.OSVersion.Platform.ToString(),
                    ["$browser"] = "gamewall-giveaway-bot",
                    ["$device"] = "gamewall-giveaway-bot"
                }
            }
        }, cancellationToken);
    }

    private async Task SendGatewayPayloadAsync(ClientWebSocket socket, object payload, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, DiscordApi.JsonOptions));
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[16 * 1024];
        using MemoryStream message = new();

        while (true)
        {
            WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }
    }
}

internal sealed class GiveawayService
{
    private const int ApplicationCommandInteraction = 2;
    private const int MessageComponentInteraction = 3;
    private const int EphemeralFlag = 64;
    private readonly DiscordApi _api;
    private readonly GiveawayStore _store;

    public GiveawayService(DiscordApi api, GiveawayStore store)
    {
        _api = api;
        _store = store;
    }

    public async Task HandleInteractionAsync(JsonElement interaction, CancellationToken cancellationToken)
    {
        InteractionContext context = InteractionContext.From(interaction);

        try
        {
            int type = interaction.GetProperty("type").GetInt32();
            if (type == ApplicationCommandInteraction)
            {
                await HandleSlashCommandAsync(context, interaction, cancellationToken);
                return;
            }

            if (type == MessageComponentInteraction)
            {
                await HandleButtonAsync(context, interaction, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            Log.Error("Erro ao processar interacao.", exception);
            await SafeRespondEphemeralAsync(context, "Nao consegui processar essa acao. Veja o console do bot para detalhes.", cancellationToken);
        }
    }

    public async Task FinishDueGiveawaysAsync(CancellationToken cancellationToken)
    {
        List<string> dueIds = await _store.ListDueIdsAsync(DateTimeOffset.UtcNow, cancellationToken);
        foreach (string id in dueIds)
        {
            await FinishGiveawayAsync(id, forcedBy: null, cancellationToken);
        }
    }

    private async Task HandleSlashCommandAsync(InteractionContext context, JsonElement interaction, CancellationToken cancellationToken)
    {
        if (!context.HasManageGuild)
        {
            await RespondEphemeralAsync(context, "Voce precisa da permissao Gerenciar Servidor para usar os comandos de sorteio.", cancellationToken);
            return;
        }

        JsonElement data = interaction.GetProperty("data");
        if (!data.TryGetProperty("options", out JsonElement options) || options.GetArrayLength() == 0)
        {
            await RespondEphemeralAsync(context, "Escolha um subcomando de `/sorteio`.", cancellationToken);
            return;
        }

        JsonElement subcommand = options[0];
        string subcommandName = subcommand.GetProperty("name").GetString() ?? string.Empty;

        switch (subcommandName)
        {
            case "criar":
                await CreateGiveawayAsync(context, subcommand, cancellationToken);
                break;
            case "encerrar":
                await EndGiveawayCommandAsync(context, subcommand, cancellationToken);
                break;
            case "cancelar":
                await CancelGiveawayCommandAsync(context, subcommand, cancellationToken);
                break;
            case "reroll":
                await RerollGiveawayCommandAsync(context, subcommand, cancellationToken);
                break;
            case "listar":
                await ListGiveawaysAsync(context, cancellationToken);
                break;
            case "info":
                await InfoGiveawayCommandAsync(context, subcommand, cancellationToken);
                break;
            case "participantes":
                await ParticipantsGiveawayCommandAsync(context, subcommand, cancellationToken);
                break;
            case "prorrogar":
                await ExtendGiveawayCommandAsync(context, subcommand, cancellationToken);
                break;
            case "stats":
                await StatsGiveawaysAsync(context, cancellationToken);
                break;
            case "limpar":
                await CleanGiveawaysAsync(context, subcommand, cancellationToken);
                break;
            default:
                await RespondEphemeralAsync(context, "Subcomando desconhecido.", cancellationToken);
                break;
        }
    }

    private async Task CreateGiveawayAsync(InteractionContext context, JsonElement subcommand, CancellationToken cancellationToken)
    {
        if (context.GuildId is null || context.ChannelId is null)
        {
            await RespondEphemeralAsync(context, "Sorteios so podem ser criados dentro de servidores.", cancellationToken);
            return;
        }

        JsonElement optionArray = subcommand.TryGetProperty("options", out JsonElement rawOptions) ? rawOptions : default;
        string? prize = SlashOptions.GetString(optionArray, "premio")?.Trim();
        string? durationText = SlashOptions.GetString(optionArray, "duracao")?.Trim();

        if (string.IsNullOrWhiteSpace(prize) || string.IsNullOrWhiteSpace(durationText))
        {
            await RespondEphemeralAsync(context, "Informe `premio` e `duracao`.", cancellationToken);
            return;
        }

        if (!DurationParser.TryParse(durationText, out TimeSpan duration, out string? durationError))
        {
            await RespondEphemeralAsync(context, durationError ?? "Duracao invalida.", cancellationToken);
            return;
        }

        int winnerCount = SlashOptions.GetInteger(optionArray, "ganhadores") ?? 1;
        if (winnerCount is < 1 or > 20)
        {
            await RespondEphemeralAsync(context, "`ganhadores` precisa ficar entre 1 e 20.", cancellationToken);
            return;
        }

        string targetChannelId = SlashOptions.GetString(optionArray, "canal") ?? context.ChannelId;
        string? roleId = SlashOptions.GetString(optionArray, "cargo");
        string? description = SlashOptions.GetString(optionArray, "descricao")?.Trim();
        int? maxParticipants = SlashOptions.GetInteger(optionArray, "limite_participantes");
        string? imageUrl = SlashOptions.GetString(optionArray, "imagem_url")?.Trim();
        string? sponsor = SlashOptions.GetString(optionArray, "patrocinador")?.Trim();
        string? colorHex = SlashOptions.GetString(optionArray, "cor_hex")?.Trim();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (!DiscordIds.IsSnowflake(targetChannelId))
        {
            await RespondEphemeralAsync(context, "O canal informado nao parece ser um canal valido do Discord.", cancellationToken);
            return;
        }

        if (!string.IsNullOrWhiteSpace(roleId) && !DiscordIds.IsSnowflake(roleId))
        {
            await RespondEphemeralAsync(context, "O cargo informado nao parece ser um cargo valido do Discord.", cancellationToken);
            return;
        }

        if (maxParticipants is not null && maxParticipants.Value < winnerCount)
        {
            await RespondEphemeralAsync(context, "`limite_participantes` nao pode ser menor que a quantidade de ganhadores.", cancellationToken);
            return;
        }

        if (!string.IsNullOrWhiteSpace(imageUrl) && !UrlValidator.IsHttpImageUrl(imageUrl))
        {
            await RespondEphemeralAsync(context, "`imagem_url` precisa ser uma URL http/https terminando em imagem comum, tipo `.png`, `.jpg`, `.jpeg`, `.gif` ou `.webp`.", cancellationToken);
            return;
        }

        if (!ColorParser.TryParse(colorHex, out int? embedColor, out string? colorError))
        {
            await RespondEphemeralAsync(context, colorError ?? "`cor_hex` invalida.", cancellationToken);
            return;
        }

        Giveaway giveaway = new()
        {
            Id = GiveawayId.Create(),
            GuildId = context.GuildId,
            ChannelId = targetChannelId,
            MessageId = string.Empty,
            CreatorId = context.UserId,
            Prize = prize,
            Description = string.IsNullOrWhiteSpace(description) ? null : description,
            RoleId = roleId,
            MaxParticipants = maxParticipants,
            ImageUrl = string.IsNullOrWhiteSpace(imageUrl) ? null : imageUrl,
            Sponsor = string.IsNullOrWhiteSpace(sponsor) ? null : sponsor,
            Color = embedColor,
            WinnerCount = winnerCount,
            CreatedAtUtc = now,
            EndsAtUtc = now.Add(duration)
        };

        DiscordMessage createdMessage = await _api.CreateMessageAsync(targetChannelId, MessageFactory.BuildGiveawayMessage(giveaway), cancellationToken);
        giveaway.MessageId = createdMessage.Id;
        await _store.AddAsync(giveaway, cancellationToken);

        await RespondEphemeralAsync(
            context,
            $"Sorteio `{giveaway.Id}` criado em <#{targetChannelId}>.\n{MessageFactory.BuildShortStatus(giveaway)}",
            cancellationToken);
    }

    private async Task EndGiveawayCommandAsync(InteractionContext context, JsonElement subcommand, CancellationToken cancellationToken)
    {
        string? id = SlashOptions.GetStringFromRequiredOption(subcommand, "id");
        if (id is null)
        {
            await RespondEphemeralAsync(context, "Informe o ID do sorteio.", cancellationToken);
            return;
        }

        Giveaway? giveaway = await RequireGiveawayAsync(context, id, cancellationToken);
        if (giveaway is null)
        {
            return;
        }

        if (giveaway.Ended || giveaway.Cancelled)
        {
            await RespondEphemeralAsync(context, $"O sorteio `{id}` ja foi encerrado ou cancelado.", cancellationToken);
            return;
        }

        Giveaway? finished = await FinishGiveawayAsync(id, context.UserId, cancellationToken);
        if (finished is null)
        {
            await RespondEphemeralAsync(context, $"Nao encontrei o sorteio `{id}`.", cancellationToken);
            return;
        }

        await RespondEphemeralAsync(context, $"Sorteio `{finished.Id}` encerrado.\n{MessageFactory.BuildShortStatus(finished)}", cancellationToken);
    }

    private async Task CancelGiveawayCommandAsync(InteractionContext context, JsonElement subcommand, CancellationToken cancellationToken)
    {
        string? id = SlashOptions.GetStringFromRequiredOption(subcommand, "id");
        if (id is null)
        {
            await RespondEphemeralAsync(context, "Informe o ID do sorteio.", cancellationToken);
            return;
        }

        Giveaway? giveaway = await RequireGiveawayAsync(context, id, cancellationToken);
        if (giveaway is null)
        {
            return;
        }

        Giveaway? cancelled = await _store.CancelAsync(id, DateTimeOffset.UtcNow, cancellationToken);
        if (cancelled is null)
        {
            await RespondEphemeralAsync(context, $"Nao encontrei o sorteio `{id}`.", cancellationToken);
            return;
        }

        await TryRefreshGiveawayMessageAsync(cancelled, cancellationToken);
        await RespondEphemeralAsync(context, $"Sorteio `{cancelled.Id}` cancelado.", cancellationToken);
    }

    private async Task RerollGiveawayCommandAsync(InteractionContext context, JsonElement subcommand, CancellationToken cancellationToken)
    {
        string? id = SlashOptions.GetStringFromRequiredOption(subcommand, "id");
        if (id is null)
        {
            await RespondEphemeralAsync(context, "Informe o ID do sorteio.", cancellationToken);
            return;
        }

        Giveaway? giveaway = await RequireGiveawayAsync(context, id, cancellationToken);
        if (giveaway is null)
        {
            return;
        }

        if (!giveaway.Ended || giveaway.Cancelled)
        {
            await RespondEphemeralAsync(context, "Reroll so funciona em sorteios encerrados e nao cancelados.", cancellationToken);
            return;
        }

        Giveaway? rerolled = await _store.RerollAsync(id, cancellationToken);
        if (rerolled is null)
        {
            await RespondEphemeralAsync(context, $"Nao encontrei o sorteio `{id}`.", cancellationToken);
            return;
        }

        await TryRefreshGiveawayMessageAsync(rerolled, cancellationToken);
        await _api.CreateMessageAsync(rerolled.ChannelId, MessageFactory.BuildWinnerAnnouncement(rerolled, reroll: true), cancellationToken);
        await RespondEphemeralAsync(context, $"Novo sorteio de ganhadores feito para `{rerolled.Id}`.\n{MessageFactory.BuildShortStatus(rerolled)}", cancellationToken);
    }

    private async Task InfoGiveawayCommandAsync(InteractionContext context, JsonElement subcommand, CancellationToken cancellationToken)
    {
        string? id = SlashOptions.GetStringFromRequiredOption(subcommand, "id");
        if (id is null)
        {
            await RespondEphemeralAsync(context, "Informe o ID do sorteio.", cancellationToken);
            return;
        }

        Giveaway? giveaway = await RequireGiveawayAsync(context, id, cancellationToken);
        if (giveaway is null)
        {
            return;
        }

        await RespondEphemeralAsync(context, MessageFactory.BuildDetailedStatus(giveaway), cancellationToken);
    }

    private async Task ParticipantsGiveawayCommandAsync(InteractionContext context, JsonElement subcommand, CancellationToken cancellationToken)
    {
        string? id = SlashOptions.GetStringFromRequiredOption(subcommand, "id");
        if (id is null)
        {
            await RespondEphemeralAsync(context, "Informe o ID do sorteio.", cancellationToken);
            return;
        }

        Giveaway? giveaway = await RequireGiveawayAsync(context, id, cancellationToken);
        if (giveaway is null)
        {
            return;
        }

        await ShowParticipantsAsync(context, giveaway, cancellationToken);
    }

    private async Task ExtendGiveawayCommandAsync(InteractionContext context, JsonElement subcommand, CancellationToken cancellationToken)
    {
        string? id = SlashOptions.GetStringFromRequiredOption(subcommand, "id");
        string? durationText = SlashOptions.GetStringFromRequiredOption(subcommand, "duracao")?.Trim();
        if (id is null || string.IsNullOrWhiteSpace(durationText))
        {
            await RespondEphemeralAsync(context, "Informe o ID e a duracao para prorrogar.", cancellationToken);
            return;
        }

        Giveaway? giveaway = await RequireGiveawayAsync(context, id, cancellationToken);
        if (giveaway is null)
        {
            return;
        }

        if (giveaway.Ended || giveaway.Cancelled)
        {
            await RespondEphemeralAsync(context, "Nao da para prorrogar sorteio encerrado ou cancelado.", cancellationToken);
            return;
        }

        if (!DurationParser.TryParse(durationText, out TimeSpan duration, out string? durationError))
        {
            await RespondEphemeralAsync(context, durationError ?? "Duracao invalida.", cancellationToken);
            return;
        }

        Giveaway? extended = await _store.ExtendAsync(id, duration, cancellationToken);
        if (extended is null)
        {
            await RespondEphemeralAsync(context, $"Nao encontrei o sorteio `{id}`.", cancellationToken);
            return;
        }

        await TryRefreshGiveawayMessageAsync(extended, cancellationToken);
        await RespondEphemeralAsync(context, $"Sorteio `{extended.Id}` prorrogado.\n{MessageFactory.BuildShortStatus(extended)}", cancellationToken);
    }

    private async Task StatsGiveawaysAsync(InteractionContext context, CancellationToken cancellationToken)
    {
        if (context.GuildId is null)
        {
            await RespondEphemeralAsync(context, "Use esse comando dentro de um servidor.", cancellationToken);
            return;
        }

        GiveawayStats stats = await _store.GetStatsAsync(context.GuildId, cancellationToken);
        await RespondEphemeralAsync(context, MessageFactory.BuildStats(stats), cancellationToken);
    }

    private async Task CleanGiveawaysAsync(InteractionContext context, JsonElement subcommand, CancellationToken cancellationToken)
    {
        if (context.GuildId is null)
        {
            await RespondEphemeralAsync(context, "Use esse comando dentro de um servidor.", cancellationToken);
            return;
        }

        int days = SlashOptions.GetInteger(subcommand.TryGetProperty("options", out JsonElement options) ? options : default, "dias") ?? 14;
        if (days is < 1 or > 365)
        {
            await RespondEphemeralAsync(context, "`dias` precisa ficar entre 1 e 365.", cancellationToken);
            return;
        }

        int removed = await _store.CleanFinishedAsync(context.GuildId, DateTimeOffset.UtcNow.AddDays(-days), cancellationToken);
        await RespondEphemeralAsync(context, $"Limpeza concluida: {removed} sorteio(s) finalizado(s) removido(s) do arquivo local.", cancellationToken);
    }

    private async Task ListGiveawaysAsync(InteractionContext context, CancellationToken cancellationToken)
    {
        if (context.GuildId is null)
        {
            await RespondEphemeralAsync(context, "Use esse comando dentro de um servidor.", cancellationToken);
            return;
        }

        List<Giveaway> active = await _store.ListActiveAsync(context.GuildId, cancellationToken);
        if (active.Count == 0)
        {
            await RespondEphemeralAsync(context, "Nao ha sorteios ativos neste servidor.", cancellationToken);
            return;
        }

        string lines = string.Join("\n", active
            .OrderBy(giveaway => giveaway.EndsAtUtc)
            .Take(15)
            .Select(giveaway => $"`{giveaway.Id}` - {giveaway.Prize} - <#{giveaway.ChannelId}> - {giveaway.ParticipantIds.Count} participante(s) - {giveaway.WinnerCount} ganhador(es) - termina <t:{giveaway.EndUnix}:R>"));

        await RespondEphemeralAsync(context, $"Sorteios ativos:\n{lines}", cancellationToken);
    }

    private async Task HandleButtonAsync(InteractionContext context, JsonElement interaction, CancellationToken cancellationToken)
    {
        string customId = interaction.GetProperty("data").GetProperty("custom_id").GetString() ?? string.Empty;
        string[] parts = customId.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || parts[0] != "gw")
        {
            await RespondEphemeralAsync(context, "Botao desconhecido.", cancellationToken);
            return;
        }

        string action = parts[1];
        string giveawayId = parts[2];
        Giveaway? giveaway = await _store.GetAsync(giveawayId, cancellationToken);
        if (giveaway is null)
        {
            await RespondEphemeralAsync(context, "Esse sorteio nao existe mais.", cancellationToken);
            return;
        }

        if (!giveaway.Ended && !giveaway.Cancelled && giveaway.EndsAtUtc <= DateTimeOffset.UtcNow)
        {
            giveaway = await FinishGiveawayAsync(giveaway.Id, forcedBy: null, cancellationToken) ?? giveaway;
        }

        if (action == "view")
        {
            await ShowParticipantsAsync(context, giveaway, cancellationToken);
            return;
        }

        if (giveaway.Ended || giveaway.Cancelled)
        {
            await RespondEphemeralAsync(context, $"Esse sorteio ja foi encerrado.\n{MessageFactory.BuildShortStatus(giveaway)}", cancellationToken);
            return;
        }

        if (!string.IsNullOrWhiteSpace(giveaway.RoleId) && !context.RoleIds.Contains(giveaway.RoleId))
        {
            await RespondEphemeralAsync(context, $"Voce precisa do cargo <@&{giveaway.RoleId}> para participar.", cancellationToken);
            return;
        }

        if (action == "join")
        {
            StoreMutation mutation = await _store.JoinAsync(giveawayId, context.UserId, cancellationToken);
            string response = mutation.Reason switch
            {
                StoreMutationReason.Full => "Esse sorteio ja atingiu o limite de participantes.",
                StoreMutationReason.NotFound => "Esse sorteio nao existe mais.",
                _ => mutation.Changed ? "Voce entrou no sorteio." : "Voce ja esta participando."
            };
            await RespondEphemeralAsync(context, $"{response}\n{MessageFactory.BuildShortStatus(mutation.Giveaway ?? giveaway)}", cancellationToken);
            if (mutation.Giveaway is not null && mutation.Changed)
            {
                await TryRefreshGiveawayMessageAsync(mutation.Giveaway, cancellationToken);
            }

            return;
        }

        if (action == "leave")
        {
            StoreMutation mutation = await _store.LeaveAsync(giveawayId, context.UserId, cancellationToken);
            string response = mutation.Changed ? "Voce saiu do sorteio." : "Voce nao estava participando.";
            await RespondEphemeralAsync(context, $"{response}\n{MessageFactory.BuildShortStatus(mutation.Giveaway ?? giveaway)}", cancellationToken);
            if (mutation.Giveaway is not null && mutation.Changed)
            {
                await TryRefreshGiveawayMessageAsync(mutation.Giveaway, cancellationToken);
            }

            return;
        }

        await RespondEphemeralAsync(context, "Acao desconhecida.", cancellationToken);
    }

    private async Task ShowParticipantsAsync(InteractionContext context, Giveaway giveaway, CancellationToken cancellationToken)
    {
        if (giveaway.ParticipantIds.Count == 0)
        {
            await RespondEphemeralAsync(context, $"Ninguem entrou nesse sorteio ainda.\n{MessageFactory.BuildShortStatus(giveaway)}", cancellationToken);
            return;
        }

        string sample = string.Join(", ", giveaway.ParticipantIds.Take(30).Select(id => $"<@{id}>"));
        string suffix = giveaway.ParticipantIds.Count > 30 ? $"\n...e mais {giveaway.ParticipantIds.Count - 30} participante(s)." : string.Empty;
        await RespondEphemeralAsync(context, $"Participantes ({giveaway.ParticipantIds.Count}):\n{sample}{suffix}\n\n{MessageFactory.BuildShortStatus(giveaway)}", cancellationToken);
    }

    private async Task<Giveaway?> FinishGiveawayAsync(string id, string? forcedBy, CancellationToken cancellationToken)
    {
        Giveaway? giveaway = await _store.FinishAsync(id, forcedBy is null ? null : DateTimeOffset.UtcNow, cancellationToken);
        if (giveaway is null || giveaway.Cancelled)
        {
            return giveaway;
        }

        await TryRefreshGiveawayMessageAsync(giveaway, cancellationToken);
        await _api.CreateMessageAsync(giveaway.ChannelId, MessageFactory.BuildWinnerAnnouncement(giveaway, reroll: false, forcedBy), cancellationToken);
        return giveaway;
    }

    private async Task<Giveaway?> RequireGiveawayAsync(InteractionContext context, string id, CancellationToken cancellationToken)
    {
        Giveaway? giveaway = await _store.GetAsync(id, cancellationToken);
        if (giveaway is null)
        {
            await RespondEphemeralAsync(context, $"Nao encontrei o sorteio `{id}`.", cancellationToken);
            return null;
        }

        if (context.GuildId is not null && giveaway.GuildId != context.GuildId)
        {
            await RespondEphemeralAsync(context, "Esse sorteio pertence a outro servidor.", cancellationToken);
            return null;
        }

        return giveaway;
    }

    private async Task TryRefreshGiveawayMessageAsync(Giveaway giveaway, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(giveaway.MessageId))
        {
            return;
        }

        try
        {
            await _api.EditMessageAsync(giveaway.ChannelId, giveaway.MessageId, MessageFactory.BuildGiveawayMessage(giveaway), cancellationToken);
        }
        catch (Exception exception)
        {
            Log.Error($"Nao consegui atualizar a mensagem do sorteio {giveaway.Id}.", exception);
        }
    }

    private Task RespondEphemeralAsync(InteractionContext context, string content, CancellationToken cancellationToken)
    {
        return _api.CreateInteractionResponseAsync(context.InteractionId, context.Token, new
        {
            type = 4,
            data = new
            {
                content = DiscordText.Truncate(content, 1900),
                flags = EphemeralFlag,
                allowed_mentions = new
                {
                    parse = Array.Empty<string>()
                }
            }
        }, cancellationToken);
    }

    private async Task SafeRespondEphemeralAsync(InteractionContext context, string content, CancellationToken cancellationToken)
    {
        try
        {
            await RespondEphemeralAsync(context, content, cancellationToken);
        }
        catch (Exception exception)
        {
            Log.Error("Nao consegui responder a interacao.", exception);
        }
    }
}

internal sealed class GiveawayScheduler
{
    private readonly GiveawayService _giveaways;
    private readonly TimeSpan _interval;

    public GiveawayScheduler(GiveawayService giveaways, TimeSpan interval)
    {
        _giveaways = giveaways;
        _interval = interval;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await _giveaways.FinishDueGiveawaysAsync(cancellationToken);
        using PeriodicTimer timer = new(_interval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            await _giveaways.FinishDueGiveawaysAsync(cancellationToken);
        }
    }
}

internal sealed class DiscordApi
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;

    public DiscordApi(string token)
    {
        _http = new HttpClient
        {
            BaseAddress = new Uri("https://discord.com/api/v10/")
        };
        _http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bot", token);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("GameWallGiveawayBot/1.0");
    }

    public async Task<string> GetGatewayUrlAsync(CancellationToken cancellationToken)
    {
        using JsonDocument? document = await SendJsonAsync(HttpMethod.Get, "gateway/bot", body: null, cancellationToken);
        if (document is null)
        {
            throw new InvalidOperationException("Discord nao retornou URL do Gateway.");
        }

        return document.RootElement.GetProperty("url").GetString() ?? throw new InvalidOperationException("URL do Gateway vazia.");
    }

    public Task RegisterCommandsAsync(string applicationId, string? guildId, CancellationToken cancellationToken)
    {
        string route = guildId is null
            ? $"applications/{applicationId}/commands"
            : $"applications/{applicationId}/guilds/{guildId}/commands";

        return SendJsonAsync(HttpMethod.Put, route, CommandPayloads.AllCommands(), cancellationToken);
    }

    public async Task<DiscordMessage> CreateMessageAsync(string channelId, object payload, CancellationToken cancellationToken)
    {
        using JsonDocument? document = await SendJsonAsync(HttpMethod.Post, $"channels/{channelId}/messages", payload, cancellationToken);
        if (document is null)
        {
            throw new InvalidOperationException("Discord nao retornou a mensagem criada.");
        }

        return new DiscordMessage(document.RootElement.GetProperty("id").GetString() ?? string.Empty);
    }

    public Task EditMessageAsync(string channelId, string messageId, object payload, CancellationToken cancellationToken)
    {
        return SendJsonAsync(HttpMethod.Patch, $"channels/{channelId}/messages/{messageId}", payload, cancellationToken);
    }

    public Task CreateInteractionResponseAsync(string interactionId, string token, object payload, CancellationToken cancellationToken)
    {
        return SendJsonAsync(HttpMethod.Post, $"interactions/{interactionId}/{token}/callback", payload, cancellationToken);
    }

    private async Task<JsonDocument?> SendJsonAsync(HttpMethod method, string route, object? body, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using HttpRequestMessage request = new(method, route);
            if (body is not null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
            }

            using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);
            string text = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == (HttpStatusCode)429 && attempt < 2)
            {
                TimeSpan delay = RateLimitDelay(text);
                Log.Info($"Rate limit do Discord. Aguardando {delay.TotalSeconds:0.00}s.");
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new DiscordApiException($"{method} {route} falhou com {(int)response.StatusCode}: {text}");
            }

            return string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text);
        }

        throw new DiscordApiException($"{method} {route} falhou por rate limit repetido.");
    }

    private static TimeSpan RateLimitDelay(string responseText)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(responseText);
            if (document.RootElement.TryGetProperty("retry_after", out JsonElement retryAfter))
            {
                return TimeSpan.FromSeconds(Math.Max(0.5, retryAfter.GetDouble() + 0.25));
            }
        }
        catch (JsonException)
        {
        }

        return TimeSpan.FromSeconds(2);
    }
}

internal sealed class DiscordApiException : Exception
{
    public DiscordApiException(string message)
        : base(message)
    {
    }
}

internal sealed record DiscordMessage(string Id);

internal static class DiscordIds
{
    public static bool IsSnowflake(string value)
    {
        return value.All(char.IsDigit) && value.Length is >= 17 and <= 20;
    }
}

internal static class UrlValidator
{
    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

    public static bool IsHttpImageUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        string path = uri.AbsolutePath;
        return ImageExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }
}

internal static class ColorParser
{
    private static readonly Regex HexColorPattern = new("^#?[0-9a-fA-F]{6}$", RegexOptions.Compiled);

    public static bool TryParse(string? input, out int? color, out string? error)
    {
        color = null;
        error = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return true;
        }

        string normalized = input.Trim();
        if (!HexColorPattern.IsMatch(normalized))
        {
            error = "`cor_hex` precisa estar no formato `5865F2` ou `#5865F2`.";
            return false;
        }

        color = Convert.ToInt32(normalized.TrimStart('#'), 16);
        return true;
    }
}

internal static class DiscordText
{
    public static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        return $"{value[..Math.Max(0, maxLength - 3)]}...";
    }
}

internal static class CommandPayloads
{
    public static object[] AllCommands()
    {
        return new object[]
        {
            new
            {
                name = "sorteio",
                description = "Crie e gerencie sorteios.",
                type = 1,
                default_member_permissions = "32",
                dm_permission = false,
                options = new object[]
                {
                    new
                    {
                        type = 1,
                        name = "criar",
                        description = "Criar um sorteio.",
                        options = new object[]
                        {
                            new { type = 3, name = "premio", description = "Premio sorteado.", required = true, max_length = 200 },
                            new { type = 3, name = "duracao", description = "Duracao: 10m, 2h, 3d ou 1d2h30m.", required = true, max_length = 40 },
                            new { type = 4, name = "ganhadores", description = "Quantidade de ganhadores.", required = false, min_value = 1, max_value = 20 },
                            new { type = 7, name = "canal", description = "Canal onde o sorteio sera enviado.", required = false, channel_types = new[] { 0, 5 } },
                            new { type = 8, name = "cargo", description = "Cargo obrigatorio para participar.", required = false },
                            new { type = 4, name = "limite_participantes", description = "Lotacao maxima do sorteio.", required = false, min_value = 1, max_value = 100000 },
                            new { type = 3, name = "imagem_url", description = "Imagem do embed do sorteio.", required = false, max_length = 500 },
                            new { type = 3, name = "cor_hex", description = "Cor do embed em HEX, exemplo: #5865F2.", required = false, max_length = 7 },
                            new { type = 3, name = "patrocinador", description = "Nome do patrocinador ou responsavel pelo premio.", required = false, max_length = 100 },
                            new { type = 3, name = "descricao", description = "Mensagem opcional exibida no embed.", required = false, max_length = 1000 }
                        }
                    },
                    new
                    {
                        type = 1,
                        name = "encerrar",
                        description = "Encerrar um sorteio agora.",
                        options = new object[]
                        {
                            new { type = 3, name = "id", description = "ID do sorteio.", required = true, max_length = 40 }
                        }
                    },
                    new
                    {
                        type = 1,
                        name = "cancelar",
                        description = "Cancelar um sorteio.",
                        options = new object[]
                        {
                            new { type = 3, name = "id", description = "ID do sorteio.", required = true, max_length = 40 }
                        }
                    },
                    new
                    {
                        type = 1,
                        name = "reroll",
                        description = "Sortear novos ganhadores em um sorteio encerrado.",
                        options = new object[]
                        {
                            new { type = 3, name = "id", description = "ID do sorteio.", required = true, max_length = 40 }
                        }
                    },
                    new
                    {
                        type = 1,
                        name = "listar",
                        description = "Listar sorteios ativos."
                    },
                    new
                    {
                        type = 1,
                        name = "info",
                        description = "Ver detalhes completos de um sorteio.",
                        options = new object[]
                        {
                            new { type = 3, name = "id", description = "ID do sorteio.", required = true, max_length = 40 }
                        }
                    },
                    new
                    {
                        type = 1,
                        name = "participantes",
                        description = "Ver participantes de um sorteio.",
                        options = new object[]
                        {
                            new { type = 3, name = "id", description = "ID do sorteio.", required = true, max_length = 40 }
                        }
                    },
                    new
                    {
                        type = 1,
                        name = "prorrogar",
                        description = "Adicionar mais tempo a um sorteio ativo.",
                        options = new object[]
                        {
                            new { type = 3, name = "id", description = "ID do sorteio.", required = true, max_length = 40 },
                            new { type = 3, name = "duracao", description = "Tempo adicional: 10m, 2h, 3d ou 1d2h30m.", required = true, max_length = 40 }
                        }
                    },
                    new
                    {
                        type = 1,
                        name = "stats",
                        description = "Ver estatisticas dos sorteios do servidor."
                    },
                    new
                    {
                        type = 1,
                        name = "limpar",
                        description = "Remover do arquivo local sorteios finalizados antigos.",
                        options = new object[]
                        {
                            new { type = 4, name = "dias", description = "Remover encerrados/cancelados com mais de X dias.", required = false, min_value = 1, max_value = 365 }
                        }
                    }
                }
            }
        };
    }
}

internal sealed class InteractionContext
{
    private const ulong PermissionAdministrator = 0x8;
    private const ulong PermissionManageGuild = 0x20;

    public required string InteractionId { get; init; }
    public required string Token { get; init; }
    public required string UserId { get; init; }
    public string? GuildId { get; init; }
    public string? ChannelId { get; init; }
    public ulong Permissions { get; init; }
    public HashSet<string> RoleIds { get; init; } = new(StringComparer.Ordinal);
    public bool HasManageGuild => (Permissions & PermissionAdministrator) != 0 || (Permissions & PermissionManageGuild) != 0;

    public static InteractionContext From(JsonElement interaction)
    {
        HashSet<string> roleIds = new(StringComparer.Ordinal);
        string userId = string.Empty;
        ulong permissions = 0;

        if (interaction.TryGetProperty("member", out JsonElement member))
        {
            if (member.TryGetProperty("user", out JsonElement memberUser))
            {
                userId = JsonHelpers.GetString(memberUser, "id") ?? string.Empty;
            }

            if (member.TryGetProperty("roles", out JsonElement roles) && roles.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement role in roles.EnumerateArray())
                {
                    string? roleId = role.GetString();
                    if (!string.IsNullOrWhiteSpace(roleId))
                    {
                        roleIds.Add(roleId);
                    }
                }
            }

            if (member.TryGetProperty("permissions", out JsonElement rawPermissions))
            {
                permissions = JsonHelpers.GetUInt64(rawPermissions);
            }
        }

        if (string.IsNullOrWhiteSpace(userId) && interaction.TryGetProperty("user", out JsonElement user))
        {
            userId = JsonHelpers.GetString(user, "id") ?? string.Empty;
        }

        return new InteractionContext
        {
            InteractionId = interaction.GetProperty("id").GetString() ?? string.Empty,
            Token = interaction.GetProperty("token").GetString() ?? string.Empty,
            UserId = userId,
            GuildId = JsonHelpers.GetString(interaction, "guild_id"),
            ChannelId = JsonHelpers.GetString(interaction, "channel_id"),
            RoleIds = roleIds,
            Permissions = permissions
        };
    }
}

internal static class SlashOptions
{
    public static string? GetStringFromRequiredOption(JsonElement subcommand, string name)
    {
        if (!subcommand.TryGetProperty("options", out JsonElement optionArray))
        {
            return null;
        }

        return GetString(optionArray, name);
    }

    public static string? GetString(JsonElement optionArray, string name)
    {
        JsonElement? option = Find(optionArray, name);
        if (option is null || !option.Value.TryGetProperty("value", out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    public static int? GetInteger(JsonElement optionArray, string name)
    {
        JsonElement? option = Find(optionArray, name);
        if (option is null || !option.Value.TryGetProperty("value", out JsonElement value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int parsed) ? parsed : null;
    }

    private static JsonElement? Find(JsonElement optionArray, string name)
    {
        if (optionArray.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement option in optionArray.EnumerateArray())
        {
            if ((option.GetProperty("name").GetString() ?? string.Empty) == name)
            {
                return option;
            }
        }

        return null;
    }
}

internal static class DurationParser
{
    private static readonly Regex DurationPattern = new(@"(\d+)\s*(s|m|h|d)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool TryParse(string input, out TimeSpan duration, out string? error)
    {
        duration = TimeSpan.Zero;
        error = null;
        string normalized = input.Trim().ToLowerInvariant();

        if (long.TryParse(normalized, out long minutesOnly))
        {
            duration = TimeSpan.FromMinutes(minutesOnly);
        }
        else
        {
            MatchCollection matches = DurationPattern.Matches(normalized);
            if (matches.Count == 0)
            {
                error = "Duracao invalida. Use formatos como `10m`, `2h`, `3d` ou `1d2h30m`.";
                return false;
            }

            string consumed = string.Concat(matches.Select(match => match.Value)).Replace(" ", string.Empty, StringComparison.Ordinal);
            if (consumed != normalized.Replace(" ", string.Empty, StringComparison.Ordinal))
            {
                error = "Duracao invalida. Use apenas numeros com `s`, `m`, `h` ou `d`.";
                return false;
            }

            foreach (Match match in matches)
            {
                long amount = long.Parse(match.Groups[1].Value);
                string unit = match.Groups[2].Value.ToLowerInvariant();
                duration += unit switch
                {
                    "s" => TimeSpan.FromSeconds(amount),
                    "m" => TimeSpan.FromMinutes(amount),
                    "h" => TimeSpan.FromHours(amount),
                    "d" => TimeSpan.FromDays(amount),
                    _ => TimeSpan.Zero
                };
            }
        }

        if (duration < TimeSpan.FromSeconds(30))
        {
            error = "A duracao minima e 30 segundos.";
            return false;
        }

        if (duration > TimeSpan.FromDays(30))
        {
            error = "A duracao maxima e 30 dias.";
            return false;
        }

        return true;
    }
}

internal sealed class GiveawayStore
{
    private static readonly JsonSerializerOptions PersistOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _path;
    private readonly Dictionary<string, Giveaway> _giveaways = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private GiveawayStore(string path)
    {
        _path = path;
    }

    public static async Task<GiveawayStore> LoadAsync(string path, CancellationToken cancellationToken)
    {
        GiveawayStore store = new(path);
        if (!File.Exists(path))
        {
            return store;
        }

        await using FileStream stream = File.OpenRead(path);
        List<Giveaway>? giveaways = await JsonSerializer.DeserializeAsync<List<Giveaway>>(stream, PersistOptions, cancellationToken);
        foreach (Giveaway giveaway in giveaways ?? new List<Giveaway>())
        {
            giveaway.Normalize();
            if (!string.IsNullOrWhiteSpace(giveaway.Id))
            {
                store._giveaways[giveaway.Id] = giveaway;
            }
        }

        return store;
    }

    public async Task AddAsync(Giveaway giveaway, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            giveaway.Normalize();
            _giveaways[giveaway.Id] = giveaway;
            await SaveNoLockAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Giveaway?> GetAsync(string id, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _giveaways.TryGetValue(id, out Giveaway? giveaway) ? giveaway.Clone() : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<string>> ListDueIdsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _giveaways.Values
                .Where(giveaway => !giveaway.Ended && !giveaway.Cancelled && giveaway.EndsAtUtc <= now)
                .Select(giveaway => giveaway.Id)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<Giveaway>> ListActiveAsync(string guildId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _giveaways.Values
                .Where(giveaway => giveaway.GuildId == guildId && !giveaway.Ended && !giveaway.Cancelled)
                .Select(giveaway => giveaway.Clone())
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<Giveaway>> ListByGuildAsync(string guildId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _giveaways.Values
                .Where(giveaway => giveaway.GuildId == guildId)
                .Select(giveaway => giveaway.Clone())
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<GiveawayStats> GetStatsAsync(string guildId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<Giveaway> guildGiveaways = _giveaways.Values
                .Where(giveaway => giveaway.GuildId == guildId)
                .ToList();

            return new GiveawayStats(
                Total: guildGiveaways.Count,
                Active: guildGiveaways.Count(giveaway => !giveaway.Ended && !giveaway.Cancelled),
                Ended: guildGiveaways.Count(giveaway => giveaway.Ended && !giveaway.Cancelled),
                Cancelled: guildGiveaways.Count(giveaway => giveaway.Cancelled),
                TotalParticipants: guildGiveaways.Sum(giveaway => giveaway.ParticipantIds.Count),
                TotalWinners: guildGiveaways.Sum(giveaway => giveaway.WinnerIds.Count));
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<StoreMutation> JoinAsync(string id, string userId, CancellationToken cancellationToken)
    {
        return MutateParticipantsAsync(id, userId, join: true, cancellationToken);
    }

    public Task<StoreMutation> LeaveAsync(string id, string userId, CancellationToken cancellationToken)
    {
        return MutateParticipantsAsync(id, userId, join: false, cancellationToken);
    }

    public async Task<Giveaway?> FinishAsync(string id, DateTimeOffset? forcedEndUtc, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_giveaways.TryGetValue(id, out Giveaway? giveaway))
            {
                return null;
            }

            if (!giveaway.Ended && !giveaway.Cancelled)
            {
                giveaway.Ended = true;
                if (forcedEndUtc is not null && giveaway.EndsAtUtc > forcedEndUtc.Value)
                {
                    giveaway.EndsAtUtc = forcedEndUtc.Value;
                }

                giveaway.WinnerIds = GiveawayDraw.Draw(giveaway.ParticipantIds, giveaway.WinnerCount);
                await SaveNoLockAsync(cancellationToken);
            }

            return giveaway.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Giveaway?> CancelAsync(string id, DateTimeOffset cancelledAtUtc, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_giveaways.TryGetValue(id, out Giveaway? giveaway))
            {
                return null;
            }

            giveaway.Cancelled = true;
            giveaway.Ended = true;
            giveaway.EndsAtUtc = cancelledAtUtc;
            giveaway.WinnerIds.Clear();
            await SaveNoLockAsync(cancellationToken);
            return giveaway.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Giveaway?> RerollAsync(string id, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_giveaways.TryGetValue(id, out Giveaway? giveaway))
            {
                return null;
            }

            if (!giveaway.Ended || giveaway.Cancelled)
            {
                return giveaway.Clone();
            }

            giveaway.WinnerIds = GiveawayDraw.Draw(giveaway.ParticipantIds, giveaway.WinnerCount);
            await SaveNoLockAsync(cancellationToken);
            return giveaway.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Giveaway?> ExtendAsync(string id, TimeSpan duration, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_giveaways.TryGetValue(id, out Giveaway? giveaway))
            {
                return null;
            }

            if (giveaway.Ended || giveaway.Cancelled)
            {
                return giveaway.Clone();
            }

            giveaway.EndsAtUtc = giveaway.EndsAtUtc.Add(duration);
            await SaveNoLockAsync(cancellationToken);
            return giveaway.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> CleanFinishedAsync(string guildId, DateTimeOffset olderThanUtc, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<string> removableIds = _giveaways.Values
                .Where(giveaway => giveaway.GuildId == guildId)
                .Where(giveaway => giveaway.Ended || giveaway.Cancelled)
                .Where(giveaway => giveaway.EndsAtUtc <= olderThanUtc)
                .Select(giveaway => giveaway.Id)
                .ToList();

            foreach (string id in removableIds)
            {
                _giveaways.Remove(id);
            }

            if (removableIds.Count > 0)
            {
                await SaveNoLockAsync(cancellationToken);
            }

            return removableIds.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StoreMutation> MutateParticipantsAsync(string id, string userId, bool join, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_giveaways.TryGetValue(id, out Giveaway? giveaway))
            {
                return new StoreMutation(null, Changed: false, StoreMutationReason.NotFound);
            }

            if (giveaway.Ended || giveaway.Cancelled || giveaway.EndsAtUtc <= DateTimeOffset.UtcNow)
            {
                return new StoreMutation(giveaway.Clone(), Changed: false);
            }

            if (join && giveaway.MaxParticipants is int maxParticipants && giveaway.ParticipantIds.Count >= maxParticipants && !giveaway.ParticipantIds.Contains(userId))
            {
                return new StoreMutation(giveaway.Clone(), Changed: false, StoreMutationReason.Full);
            }

            bool changed = join
                ? giveaway.ParticipantIds.Add(userId)
                : giveaway.ParticipantIds.Remove(userId);

            if (changed)
            {
                await SaveNoLockAsync(cancellationToken);
            }

            return new StoreMutation(giveaway.Clone(), changed);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveNoLockAsync(CancellationToken cancellationToken)
    {
        string? directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_path}.tmp";
        string json = JsonSerializer.Serialize(_giveaways.Values.OrderBy(giveaway => giveaway.CreatedAtUtc).ToList(), PersistOptions);
        await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, cancellationToken);
        File.Move(tempPath, _path, overwrite: true);
    }
}

internal sealed record StoreMutation(Giveaway? Giveaway, bool Changed, StoreMutationReason Reason = StoreMutationReason.None);

internal enum StoreMutationReason
{
    None,
    Full,
    NotFound
}

internal sealed record GiveawayStats(int Total, int Active, int Ended, int Cancelled, int TotalParticipants, int TotalWinners);

internal sealed class Giveaway
{
    public string Id { get; set; } = string.Empty;
    public string GuildId { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public string MessageId { get; set; } = string.Empty;
    public string CreatorId { get; set; } = string.Empty;
    public string Prize { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? RoleId { get; set; }
    public int? MaxParticipants { get; set; }
    public string? ImageUrl { get; set; }
    public string? Sponsor { get; set; }
    public int? Color { get; set; }
    public int WinnerCount { get; set; } = 1;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset EndsAtUtc { get; set; }
    public bool Ended { get; set; }
    public bool Cancelled { get; set; }
    public HashSet<string> ParticipantIds { get; set; } = new(StringComparer.Ordinal);
    public List<string> WinnerIds { get; set; } = new();

    [JsonIgnore]
    public long EndUnix => EndsAtUtc.ToUnixTimeSeconds();

    public void Normalize()
    {
        ParticipantIds ??= new HashSet<string>(StringComparer.Ordinal);
        ParticipantIds = new HashSet<string>(ParticipantIds.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.Ordinal);
        WinnerIds ??= new List<string>();
        WinnerCount = Math.Clamp(WinnerCount, 1, 20);
        if (MaxParticipants is <= 0)
        {
            MaxParticipants = null;
        }
    }

    public Giveaway Clone()
    {
        return new Giveaway
        {
            Id = Id,
            GuildId = GuildId,
            ChannelId = ChannelId,
            MessageId = MessageId,
            CreatorId = CreatorId,
            Prize = Prize,
            Description = Description,
            RoleId = RoleId,
            MaxParticipants = MaxParticipants,
            ImageUrl = ImageUrl,
            Sponsor = Sponsor,
            Color = Color,
            WinnerCount = WinnerCount,
            CreatedAtUtc = CreatedAtUtc,
            EndsAtUtc = EndsAtUtc,
            Ended = Ended,
            Cancelled = Cancelled,
            ParticipantIds = new HashSet<string>(ParticipantIds, StringComparer.Ordinal),
            WinnerIds = new List<string>(WinnerIds)
        };
    }
}

internal static class GiveawayDraw
{
    public static List<string> Draw(IEnumerable<string> participants, int winnerCount)
    {
        List<string> pool = participants.Distinct(StringComparer.Ordinal).ToList();
        List<string> winners = new();

        while (pool.Count > 0 && winners.Count < winnerCount)
        {
            int index = RandomNumberGenerator.GetInt32(pool.Count);
            winners.Add(pool[index]);
            pool.RemoveAt(index);
        }

        return winners;
    }
}

internal static class GiveawayId
{
    public static string Create()
    {
        return $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():x}{RandomNumberGenerator.GetHexString(3).ToLowerInvariant()}";
    }
}

internal static class MessageFactory
{
    private const int DiscordBlurple = 0x5865F2;
    private const int DiscordGreen = 0x57F287;
    private const int DiscordRed = 0xED4245;

    public static object BuildGiveawayMessage(Giveaway giveaway)
    {
        bool closed = giveaway.Ended || giveaway.Cancelled;
        bool full = !closed && IsFull(giveaway);
        object embed = BuildGiveawayEmbed(giveaway);
        return new
        {
            embeds = new[] { embed },
            components = new object[]
            {
                new
                {
                    type = 1,
                    components = new object[]
                    {
                        Button(style: 3, label: full ? "Lotado" : "Participar", customId: $"gw:join:{giveaway.Id}", disabled: closed || full),
                        Button(style: 4, label: "Sair", customId: $"gw:leave:{giveaway.Id}", disabled: closed),
                        Button(style: 2, label: "Ver participantes", customId: $"gw:view:{giveaway.Id}", disabled: false)
                    }
                }
            },
            allowed_mentions = new
            {
                parse = Array.Empty<string>()
            }
        };
    }

    public static string BuildShortStatus(Giveaway giveaway)
    {
        return string.Join("\n", new[]
        {
            $"Participantes: **{giveaway.ParticipantIds.Count}**",
            $"Lotacao: {BuildCapacity(giveaway)}",
            $"Tempo restante: {BuildRemainingTime(giveaway)}",
            $"Termina em: <t:{giveaway.EndUnix}:F>",
            $"Quantidade de ganhadores: **{giveaway.WinnerCount}**"
        });
    }

    public static string BuildDetailedStatus(Giveaway giveaway)
    {
        string winners = giveaway.WinnerIds.Count == 0
            ? "Ainda sem resultado."
            : string.Join(", ", giveaway.WinnerIds.Select(id => $"<@{id}>"));

        return string.Join("\n", new[]
        {
            $"Sorteio `{giveaway.Id}`",
            $"Premio: **{giveaway.Prize}**",
            $"Status: **{BuildPlainStatus(giveaway)}**",
            $"Canal: <#{giveaway.ChannelId}>",
            $"Criador: <@{giveaway.CreatorId}>",
            $"Participantes: **{giveaway.ParticipantIds.Count}**",
            $"Lotacao: {BuildCapacity(giveaway)}",
            $"Ganhadores configurados: **{giveaway.WinnerCount}**",
            $"Tempo restante: {BuildRemainingTime(giveaway)}",
            $"Criado em: <t:{giveaway.CreatedAtUtc.ToUnixTimeSeconds()}:F>",
            $"Termina em: <t:{giveaway.EndUnix}:F>",
            $"Cargo obrigatorio: {(string.IsNullOrWhiteSpace(giveaway.RoleId) ? "Nenhum" : $"<@&{giveaway.RoleId}>")}",
            $"Patrocinador: {(string.IsNullOrWhiteSpace(giveaway.Sponsor) ? "Nao informado" : giveaway.Sponsor)}",
            $"Resultado: {winners}"
        });
    }

    public static string BuildStats(GiveawayStats stats)
    {
        return string.Join("\n", new[]
        {
            "Estatisticas de sorteios do servidor:",
            $"Total no arquivo local: **{stats.Total}**",
            $"Ativos: **{stats.Active}**",
            $"Encerrados: **{stats.Ended}**",
            $"Cancelados: **{stats.Cancelled}**",
            $"Participacoes registradas: **{stats.TotalParticipants}**",
            $"Ganhadores sorteados: **{stats.TotalWinners}**"
        });
    }

    public static object BuildWinnerAnnouncement(Giveaway giveaway, bool reroll, string? forcedBy = null)
    {
        string title = reroll ? "Novos ganhadores" : "Sorteio encerrado";
        string winners = giveaway.WinnerIds.Count == 0
            ? "Sem participantes suficientes. Nao houve ganhadores."
            : string.Join(", ", giveaway.WinnerIds.Select(id => $"<@{id}>"));

        string forcedLine = forcedBy is null ? string.Empty : $"\nEncerrado manualmente por <@{forcedBy}>.";
        string winnerCountLine = giveaway.WinnerIds.Count == giveaway.WinnerCount
            ? $"{giveaway.WinnerIds.Count} de {giveaway.WinnerCount}"
            : $"{giveaway.WinnerIds.Count} de {giveaway.WinnerCount} solicitados";

        return new
        {
            content = giveaway.WinnerIds.Count == 0 ? null : winners,
            embeds = new object[]
            {
                new
                {
                    title,
                    description = $"Premio: **{giveaway.Prize}**\nParticipantes: **{giveaway.ParticipantIds.Count}**\nGanhadores sorteados: **{winnerCountLine}**\nResultado: {winners}{forcedLine}",
                    color = DiscordGreen,
                    footer = new
                    {
                        text = $"ID: {giveaway.Id}"
                    }
                }
            },
            allowed_mentions = new
            {
                parse = new[] { "users" }
            }
        };
    }

    private static object BuildGiveawayEmbed(Giveaway giveaway)
    {
        string status = giveaway.Cancelled ? "Cancelado" : giveaway.Ended ? "Encerrado" : "Aberto";
        int color = giveaway.Cancelled ? DiscordRed : giveaway.Ended ? DiscordGreen : giveaway.Color ?? DiscordBlurple;
        List<object> fields = new()
        {
            new { name = "Participantes", value = $"**{giveaway.ParticipantIds.Count}** pessoa(s)", inline = true },
            new { name = "Lotacao", value = BuildCapacity(giveaway), inline = true },
            new { name = "Tempo restante", value = BuildRemainingTime(giveaway), inline = true },
            new { name = "Ganhadores", value = $"**{giveaway.WinnerCount}** ganhador(es)", inline = true },
            new { name = "Termina em", value = $"<t:{giveaway.EndUnix}:F>", inline = true },
            new { name = "Requisito", value = string.IsNullOrWhiteSpace(giveaway.RoleId) ? "Nenhum" : $"<@&{giveaway.RoleId}>", inline = true },
            new { name = "ID", value = $"`{giveaway.Id}`", inline = true }
        };

        if (!string.IsNullOrWhiteSpace(giveaway.Sponsor))
        {
            fields.Add(new { name = "Patrocinador", value = giveaway.Sponsor, inline = true });
        }

        if (giveaway.Ended && !giveaway.Cancelled)
        {
            string winners = giveaway.WinnerIds.Count == 0
                ? "Sem ganhadores."
                : string.Join(", ", giveaway.WinnerIds.Select(id => $"<@{id}>"));
            fields.Add(new { name = "Resultado", value = winners, inline = false });
        }

        return new
        {
            title = $"Sorteio {status}: {giveaway.Prize}",
            description = string.IsNullOrWhiteSpace(giveaway.Description)
                ? "Clique em Participar para entrar no sorteio. O bot sorteia automaticamente quando o tempo acabar."
                : giveaway.Description,
            color,
            fields,
            image = string.IsNullOrWhiteSpace(giveaway.ImageUrl) ? null : new { url = giveaway.ImageUrl },
            footer = new
            {
                text = $"Criado por {giveaway.CreatorId} | ID {giveaway.Id}"
            },
            timestamp = giveaway.EndsAtUtc.ToString("O")
        };
    }

    private static bool IsFull(Giveaway giveaway)
    {
        return giveaway.MaxParticipants is int maxParticipants && giveaway.ParticipantIds.Count >= maxParticipants;
    }

    private static string BuildCapacity(Giveaway giveaway)
    {
        if (giveaway.MaxParticipants is null)
        {
            return "Sem limite";
        }

        string suffix = IsFull(giveaway) ? " - lotado" : string.Empty;
        return $"**{giveaway.ParticipantIds.Count}/{giveaway.MaxParticipants.Value}**{suffix}";
    }

    private static string BuildPlainStatus(Giveaway giveaway)
    {
        if (giveaway.Cancelled)
        {
            return "Cancelado";
        }

        if (giveaway.Ended)
        {
            return "Encerrado";
        }

        return IsFull(giveaway) ? "Aberto, mas lotado" : "Aberto";
    }

    private static string BuildRemainingTime(Giveaway giveaway)
    {
        if (giveaway.Cancelled)
        {
            return "Cancelado";
        }

        if (giveaway.Ended)
        {
            return "Encerrado";
        }

        return $"<t:{giveaway.EndUnix}:R>";
    }

    private static Dictionary<string, object?> Button(int style, string label, string customId, bool disabled)
    {
        return new Dictionary<string, object?>
        {
            ["type"] = 2,
            ["style"] = style,
            ["label"] = label,
            ["custom_id"] = customId,
            ["disabled"] = disabled
        };
    }
}

internal static class JsonHelpers
{
    public static string? GetString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    public static ulong GetUInt64(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String when ulong.TryParse(element.GetString(), out ulong parsed) => parsed,
            JsonValueKind.Number when element.TryGetUInt64(out ulong parsed) => parsed,
            _ => 0
        };
    }
}

internal static class Log
{
    public static void Info(string message)
    {
        Console.WriteLine($"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {message}");
    }

    public static void Error(string message, Exception exception)
    {
        Console.Error.WriteLine($"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {message}");
        Console.Error.WriteLine(exception);
    }
}
