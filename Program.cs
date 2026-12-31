using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

var botToken = "9233877119:AAESE17vkDkk22Id9e_SHita6Ovu8BLi2h4";
var workerUrl = "https://red-tree-e14e.assevrugin1109.workers.dev";
var hordeApiKey = "dUfJHZIlYtDmKuM4VbM1zw";

var bot = new TelegramBotClient(new TelegramBotClientOptions(botToken, workerUrl));
using var cts = new CancellationTokenSource();

_ = Task.Run(async () =>
{
    bot.StartReceiving(
        updateHandler: HandleUpdateAsync,
        errorHandler: HandleErrorAsync,
        receiverOptions: new ReceiverOptions { AllowedUpdates = new[] { UpdateType.Message } },
        cancellationToken: cts.Token
    );

    Console.WriteLine("Бот запущен! Иди в телеграм и напиши ему.");
    await Task.Delay(Timeout.Infinite, cts.Token);
});

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.MapGet("/", () => "OK");
app.Run();

async Task HandleUpdateAsync(ITelegramBotClient botClient, Update update, CancellationToken ct)
{
    if (update.Message is not { Text: { } text } msg) return;
    var chatId = msg.Chat.Id;

    if (text.StartsWith("/start"))
    {
        await botClient.SendMessage(chatId, "Привет! Пришли текст, я сгенерирую картинку через AI Horde.\n⚠️ Только 18+", cancellationToken: ct);
        return;
    }

    try
    {
        await botClient.SendChatAction(chatId, ChatAction.UploadPhoto, cancellationToken: ct);
        await botClient.SendMessage(chatId, "⏳ Генерирую через AI Horde, подожди 20–90 сек...", cancellationToken: ct);

        byte[] imageBytes = await GenerateWithHordeAsync(text, ct);

        using var stream = new MemoryStream(imageBytes);
        await botClient.SendPhoto(chatId, InputFile.FromStream(stream, "result.jpg"), "Готово! (AI Horde)", cancellationToken: ct);
    }
    catch (Exception ex)
    {
        await botClient.SendMessage(chatId, $"Ошибка: {ex.Message}", cancellationToken: ct);
    }
}

async Task<byte[]> GenerateWithHordeAsync(string userText, CancellationToken ct)
{
    using var http = new HttpClient();
    http.DefaultRequestHeaders.Add("apikey", hordeApiKey);
    http.DefaultRequestHeaders.Add("Client-Agent", "FeetFanBot:1.0");

    string lastError = "";

    for (int attempt = 1; attempt <= 2; attempt++)
    {
        var payload = new
        {
            prompt = $"{userText}, realistic bare feet, detailed toes, natural anatomy, high quality photo",
            negative_prompt = "ugly, deformed, extra limbs, fused toes, bad anatomy, missing toes, extra digits",
            allow_downgrade = true,
            r2 = false,
            @params = new
            {
                width = 512,
                height = 512,
                steps = 15,
                cfg_scale = 7.0
            },
            nsfw = true,
            models = new[] { "stable_diffusion" }
        };

        var json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await http.PostAsync("https://aihorde.net/api/v2/generate/async", content, ct);
        var respText = await resp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(respText);
        if (!doc.RootElement.TryGetProperty("id", out var idProp))
            throw new Exception($"AI Horde: {respText}");

        string jobId = idProp.GetString()!;

        for (int i = 0; i < 45; i++)
        {
            await Task.Delay(4000, ct);
            var checkResp = await http.GetStringAsync($"https://aihorde.net/api/v2/generate/check/{jobId}", ct);
        using var checkDoc = JsonDocument.Parse(checkResp);
            var root = checkDoc.RootElement;

            if (root.TryGetProperty("faulted", out var faulted) && faulted.GetBoolean())
                break;

            if (root.GetProperty("done").GetBoolean())
                break;

            if (i == 44)
                throw new Exception("AI Horde: очередь слишком длинная, попробуй позже.");
        }

        var statusResp = await http.GetStringAsync($"https://aihorde.net/api/v2/generate/status/{jobId}", ct);
        using var statusDoc = JsonDocument.Parse(statusResp);
        var statusRoot = statusDoc.RootElement;

        if (statusRoot.TryGetProperty("faulted", out var stFaulted) && stFaulted.GetBoolean())
            continue;

        if (!statusRoot.TryGetProperty("generations", out var gens) || gens.GetArrayLength() == 0)
            continue;

        var gen = gens[0];

        if (gen.TryGetProperty("censored", out var censored) && censored.GetBoolean())
        {
            lastError = "censored (цензура воркера)";
            continue;
        }

        string img = gen.TryGetProperty("img", out var imgProp) ? imgProp.GetString() ?? "" : "";

        if (string.IsNullOrWhiteSpace(img) || img == "faulted" || img == "censored")
        {
            lastError = $"пустой статус: {img}";
            continue;
        }

        if (img.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            img.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            using var imgHttp = new HttpClient();
            imgHttp.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");

            try
            {
                byte[] directBytes = await imgHttp.GetByteArrayAsync(img, ct);
                if (IsValidImage(directBytes))
                    return directBytes;
                lastError = $"прямая ссылка вернула не картинку ({directBytes.Length} байт)";
            }
            catch (Exception ex1)
            {
                lastError = $"ошибка прямой загрузки: {ex1.Message}";

                try
                {
                    string proxyUrl = "https://wsrv.nl/?url=" + Uri.EscapeDataString(img);
                    byte[] proxyBytes = await imgHttp.GetByteArrayAsync(proxyUrl, ct);
                    if (IsValidImage(proxyBytes))
                        return proxyBytes;
                    lastError += $"; wsrv вернул не картинку ({proxyBytes.Length} байт)";
                }
                catch (Exception ex2)
                {
                    lastError += $"; ошибка wsrv: {ex2.Message}";
                }
            }
            continue;
        }

        string clean = img.Replace('-', '+').Replace('_', '/');
        clean = Regex.Replace(clean, @"[^A-Za-z0-9+/=]", "");
        while (clean.Length % 4 != 0)
            clean += "=";

        try
        {
            byte[] bytes = Convert.FromBase64String(clean);
            if (IsValidImage(bytes))
                return bytes;
            lastError = $"Base64 декодирован, но это не картинка ({bytes.Length} байт)";
        }
        catch (Exception ex)
        {
            lastError = $"ошибка Base64: {ex.Message}";
        }
    }

    throw new Exception($"AI Horde не смог вернуть картинку: {lastError}");
}

static bool IsValidImage(byte[] bytes)
{
    if (bytes == null || bytes.Length < 200) return false;
    bool isJpeg = bytes[0] == 0xFF && bytes[1] == 0xD8;
    bool isPng = bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
    bool isWebp = bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[8] == 0x57 && bytes[9] == 0x45;
    return isJpeg || isPng || isWebp;
}

Task HandleErrorAsync(ITelegramBotClient botClient, Exception ex, CancellationToken ct)
{
    Console.WriteLine($"Ошибка: {ex.Message}");
    return Task.CompletedTask;
}