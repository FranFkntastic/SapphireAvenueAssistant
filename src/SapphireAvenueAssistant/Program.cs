using System.Text.Json;
using System.Text.Json.Serialization;
using SapphireAvenueAssistant.Configuration;
using SapphireAvenueAssistant.Discord;
using SapphireAvenueAssistant.Relay;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 64 * 1024);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

var sapphireOptions = builder.Configuration
    .GetSection("SapphireAvenue")
    .Get<SapphireAvenueOptions>() ?? new SapphireAvenueOptions();
builder.Services.AddSingleton(sapphireOptions);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<RelayStore>();
builder.Services.AddSingleton<RelayAuthenticator>();
builder.Services.AddSingleton<DiscordRequestVerifier>();
builder.Services.AddHttpClient("DiscordMentionSearch", client =>
{
    client.BaseAddress = new Uri("https://discord.com/api/v10/");
    client.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddSingleton(services => new DiscordMentionResolver(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("DiscordMentionSearch"),
    services.GetRequiredService<SapphireAvenueOptions>(),
    services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<ILogger<DiscordMentionResolver>>()));
builder.Services.AddHttpClient<IDiscordApiClient, DiscordApiClient>(client =>
{
    client.BaseAddress = new Uri("https://discord.com/api/v10/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddHttpClient("DiscordCommandRegistration", client =>
{
    client.BaseAddress = new Uri("https://discord.com/api/v10/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton(services => new DiscordCommandRegistrationService(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("DiscordCommandRegistration"),
    services.GetRequiredService<SapphireAvenueOptions>(),
    services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<ILogger<DiscordCommandRegistrationService>>()));
builder.Services.AddHostedService(services => services.GetRequiredService<DiscordCommandRegistrationService>());
builder.Services.AddHostedService<DiscordInboundPublisher>();
builder.Services.AddHostedService<RelayHealthMonitor>();
builder.Services.AddSingleton<DiscordReactionWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<DiscordReactionWorker>());
builder.Services.AddHttpClient<IDiscordMemberAuthority, DiscordMemberAuthority>(client =>
{
    client.BaseAddress = new Uri("https://discord.com/api/v10/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<InGameCommandWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<InGameCommandWorker>());
builder.Services.AddSingleton<ChannelMessageIngestor>();
builder.Services.AddSingleton<DiscordGatewayService>();
builder.Services.AddHostedService(services => services.GetRequiredService<DiscordGatewayService>());

var app = builder.Build();
await app.Services.GetRequiredService<RelayStore>().InitializeAsync();

app.MapGet(
    "/",
    () => Results.Ok(new
    {
        service = "Sapphire Avenue Discord Bridge",
        apiVersion = 1
    }));
app.MapGet(
    "/healthz",
    async Task<IResult> (
        RelayStore store,
        DiscordCommandRegistrationService commandRegistration,
        DiscordGatewayService gateway,
        CancellationToken cancellationToken) =>
    {
        var relayConfiguration = await store.GetCommunityConfigurationAsync(
            sapphireOptions.Discord.GuildId,
            cancellationToken);
        var relayNodes = await store.CountActiveNodesAsync(cancellationToken);
        return Results.Ok(new
        {
            status = sapphireOptions.Discord.CanVerifyInteractions &&
            sapphireOptions.Discord.CanPublish &&
            relayConfiguration is not null &&
            relayNodes > 0 &&
            sapphireOptions.Relay.CanIssueConnectionStrings &&
            commandRegistration.Status == "ready"
                ? "ready"
                : "configuration-required",
            discordInteractions = sapphireOptions.Discord.CanVerifyInteractions,
            discordPublication = sapphireOptions.Discord.CanPublish,
            discordCommands = commandRegistration.Status,
            discordGateway = gateway.Status,
            pairingBootstrap = sapphireOptions.Relay.CanIssueConnectionStrings,
            relayConfigured = relayConfiguration is not null,
            relayNodes
        });
    });
app.MapDiscordInteractions();
app.MapRelayEndpoints();

app.Run();

public partial class Program;
