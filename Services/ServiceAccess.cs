using System.Net.Http;
using Dnex.Models;

namespace Dnex.Services;

/// <summary>
/// Решает, открыт ли ИИ-сервис, по ответу его API или сайта. Доступ засчитывается только при ожидаемом ответе.
/// Блокировка, страница-заглушка, редирект и ошибка сервера доступом не считаются.
/// Одна и та же логика используется и при проверке серверов, и в блоке «Проверка подключения».
/// Признаки сняты с живых ответов: напрямую из заблокированного региона и через прокси Smart DNS.
/// </summary>
public static class ServiceAccess
{
    public enum Result { Open, Closed, Error, BrowserCheck, RateLimited, ErrorPage, Unchecked }

    private static readonly int[] DefaultOk = { 200, 401 };

    /// <summary>
    /// Признаки закрытого сайта: claude.ai из заблокированного региона уводит на claude.com/app-unavailable-in-region,
    /// Google отправляет помеченный адрес прокси на капчу google.com/sorry.
    /// </summary>
    private static readonly string[] WebBlockMarkers = { "app-unavailable-in-region", "google.com/sorry" };

    /// <summary>Страница проверки Cloudflare не подтверждает, что браузер пройдет проверку.</summary>
    private static readonly string[] ChallengeMarkers = { "challenge-platform", "cf-chl", "cf_chl" };

    /// <summary>Ответ API: код и тело. Без ключа нормой является 401 с текстом ошибки самого сервиса.</summary>
    public static Result Classify(CheckTarget t, int code, string body)
    {
        if (t.BlockedStatusCodes.Contains(code) ||
            t.BlockedMarkers.Any(m => body.Contains(m, StringComparison.OrdinalIgnoreCase)))
            return Result.Closed;

        IEnumerable<int> ok = t.OkStatusCodes.Count > 0 ? t.OkStatusCodes : DefaultOk;
        if (ok.Contains(code))
        {
            // Код подходит, но ответ должен быть от самого сервиса, а не от чужого прокси или заглушки
            if (t.OkMarkers.Count > 0 && !t.OkMarkers.Any(m => body.Contains(m, StringComparison.OrdinalIgnoreCase)))
                return Result.Error;
            return Result.Open;
        }

        // Остальные 4xx (в том числе страница защиты Cloudflare) считаем закрытым доступом.
        // Редиректы (3xx), 5xx и прочее — сервис не ответил нормально, это не доказательство доступа.
        return code >= 400 && code < 500 ? Result.Closed : Result.Error;
    }

    /// <summary>Ответ сайта. Проверку браузера и временное ограничение отличаем от явного запрета.</summary>
    public static Result ClassifyWeb(CheckTarget t, int code, string body, string? location = null)
    {
        if (WebBlockMarkers.Any(m => body.Contains(m, StringComparison.OrdinalIgnoreCase)
                                  || (location?.Contains(m, StringComparison.OrdinalIgnoreCase) ?? false)))
            return Result.Closed;

        if (code == 429) return Result.RateLimited;
        if (body.Contains("Unable to load site", StringComparison.OrdinalIgnoreCase)) return Result.ErrorPage;
        if ((code is 403 or 503 && ChallengeMarkers.Any(m => body.Contains(m, StringComparison.OrdinalIgnoreCase))) ||
            body.Contains("cf-chl-opt", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("_cf_chl_opt", StringComparison.OrdinalIgnoreCase))
            return Result.BrowserCheck;
        if (code >= 300 && code < 400)
        {
            if (string.IsNullOrEmpty(location)) return Result.Error;
            if (!Uri.TryCreate(location, UriKind.Absolute, out var to)) return Result.Open; // относительный адрес: тот же сайт
            return SameSite(t.Host, to.Host) ? Result.Open : Result.Error;
        }
        if (code == 403) return Result.Closed;
        return code >= 200 && code < 300 ? Result.Open : Result.Error;
    }

    internal static string WebReason(Result result) => result switch
    {
        Result.Open => "Сайт ответил",
        Result.Closed => "Сайт отказал в доступе",
        Result.BrowserCheck => "Сайт просит пройти проверку в браузере",
        Result.RateLimited => "Сайт временно ограничил запросы. Попробуйте позже",
        Result.ErrorPage => "Вместо сайта получена страница ошибки",
        Result.Unchecked => "Проверен только API. Нажмите «Проверить все»",
        _ => "Доступ к сайту подтвердить не удалось",
    };

    /// <summary>Редирект на проверку Google «sorry» (капча или проверка «вы не робот»).</summary>
    public static bool IsGoogleSorry(string? location) =>
        location != null && location.Contains("google.com/sorry", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Ответ страницы «sorry»: Google пропускает дальше без капчи. Так бывает, когда адрес выхода помечен мягко:
    /// страница сразу уводит обратно на сайт с отметкой GOOGLE_ABUSE_EXEMPTION, браузер проходит этот шаг незаметно
    /// и сайт открывается. С настоящей капчей ответ другой: 429 или страница с капчей.
    /// </summary>
    public static bool PassesWithoutCaptcha(int code, string? location) =>
        code is >= 300 and < 400 && location != null && location.Contains("GOOGLE_ABUSE_EXEMPTION", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Открыть страницу «sorry» тем же клиентом (тот же маршрут, что у браузера) и узнать, пропускает ли Google без капчи.
    /// Только https и только google.com: на чужой адрес из ответа запрос не уходит.
    /// </summary>
    public static async Task<bool> GoogleSorryPassesAsync(HttpClient http, string location, CancellationToken ct)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps
            || !(u.Host.Equals("google.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase)))
            return false;
        try
        {
            using var resp = await SupportTrace.GetAsync(http, location, HttpCompletionOption.ResponseHeadersRead, ct, "Проверка Google «sorry»").ConfigureAwait(false);
            return PassesWithoutCaptcha((int)resp.StatusCode, resp.Headers.Location?.ToString());
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    /// <summary>Один и тот же сайт: совпадают два последних уровня домена (accounts.google.com и www.google.com).</summary>
    internal static bool SameSite(string a, string b)
    {
        static string Root(string h)
        {
            var parts = h.TrimEnd('.').ToLowerInvariant().Split('.');
            return parts.Length <= 2 ? string.Join('.', parts) : string.Join('.', parts[^2..]);
        }
        return Root(a) == Root(b);
    }
}
