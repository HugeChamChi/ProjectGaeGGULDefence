using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

/// <summary>
/// Google Play 무효 구매 목록(<c>purchases.voidedpurchases.list</c>). 뒤끝 환불 관리(PRO) 없이 환불을 찾는다(2026-12-26 결정).
/// 서비스 계정 키는 gitignore된 <c>google-play-refund.{환경}.local.json</c>을 펑션에 넣은 리소스로만 읽는다.
/// </summary>
internal static class GooglePlayVoided
{
    internal const string ResourceName = "GooglePlayRefund.json";
    private const string Scope = "https://www.googleapis.com/auth/androidpublisher";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private const string ListUrl = "https://androidpublisher.googleapis.com/androidpublisher/v3/applications/"
        + GoogleReceipt.PackageName + "/purchases/voidedpurchases";
    // 시간 제한은 요청마다 마감 토큰으로 건다.
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    internal sealed record ServiceKey(string Email, string PrivateKey, string KeyId);
    internal sealed record Entry(string ReceiptId, string OrderHash);
    /// <summary>한 쪽 목록. <c>Skipped</c>는 형식이 다르거나 부분 수량 환불이라 자동 회수하지 않은 항목 수.</summary>
    internal sealed record Page(IReadOnlyList<Entry> Entries, string NextPageToken, int Skipped);
    /// <summary>Status: ok, auth(401·403), throttled(429), retry(그 밖의 실패·시간 초과).</summary>
    internal sealed record Fetch(string Status, Page Page);

    private static readonly Lazy<ServiceKey> Embedded = new(() =>
    {
        using var stream = typeof(GooglePlayVoided).Assembly.GetManifestResourceStream(ResourceName);
        return stream == null ? null : ReadKey(stream);
    });
    internal static ServiceKey Key => Embedded.Value;

    /// <summary>Google Cloud에서 받은 서비스 계정 JSON 원본. 형식이 다르면 null(전역 환불 확인만 꺼진다).</summary>
    internal static ServiceKey ReadKey(Stream stream)
    {
        try
        {
            using var reader = new StreamReader(stream);
            var json = JObject.Parse(reader.ReadToEnd());
            string email = Text(json["client_email"]), key = Text(json["private_key"]);
            if (Text(json["type"]) != "service_account" || string.IsNullOrEmpty(email) || string.IsNullOrEmpty(key)) return null;
            // 깨진 개인키는 매번 서명에서 실패하므로 여기서 거른다.
            using (var rsa = RSA.Create()) rsa.ImportFromPem(key);
            return new ServiceKey(email, key, Text(json["private_key_id"]));
        }
        catch (Exception error) when (error is JsonException or ArgumentException or CryptographicException) { return null; }
    }

    /// <summary>서비스 계정 OAuth용 RS256 JWT. 유효기간 1시간.</summary>
    internal static string SignJwt(ServiceKey key, DateTimeOffset now)
    {
        var header = new JObject { ["alg"] = "RS256", ["typ"] = "JWT" };
        if (!string.IsNullOrEmpty(key.KeyId)) header["kid"] = key.KeyId;
        long iat = now.ToUnixTimeSeconds();
        var claims = new JObject { ["iss"] = key.Email, ["scope"] = Scope, ["aud"] = TokenUrl, ["iat"] = iat, ["exp"] = iat + 3600 };
        string unsigned = Base64Url(Encoding.UTF8.GetBytes(header.ToString(Formatting.None))) + "."
            + Base64Url(Encoding.UTF8.GetBytes(claims.ToString(Formatting.None)));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(key.PrivateKey);
        return unsigned + "." + Base64Url(rsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    internal static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // 인스턴스당 액세스 토큰 캐시. 만료 60초 전에 새로 받는다.
    private static string cachedToken;
    private static DateTimeOffset cachedUntil;

    /// <summary>
    /// 무효 구매 한 쪽을 받는다. 조회 구간(<paramref name="startMs"/>~<paramref name="endMs"/>)을 고정해야 이어 받을 때 순서가 같다.
    /// 인앱 상품만(type 0), 부분 수량 환불은 받지 않는다(상품은 수량 1만 판다).
    /// </summary>
    internal static async Task<Fetch> ListAsync(ServiceKey key, long startMs, long endMs, string pageToken, CancellationToken deadline)
    {
        try
        {
            string token = await AccessTokenAsync(key, deadline);
            if (token == null) return new Fetch("auth", null);
            string url = ListUrl + "?startTime=" + startMs + "&endTime=" + endMs + "&maxResults=1000"
                + (string.IsNullOrEmpty(pageToken) ? "" : "&token=" + Uri.EscapeDataString(pageToken));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await Http.SendAsync(request, deadline);
            string status = Classify(response.StatusCode);
            if (status == "auth") cachedToken = null;
            if (status != "ok") return new Fetch(status, null);
            var page = ParsePage(JObject.Parse(await response.Content.ReadAsStringAsync(deadline)));
            return page == null ? new Fetch("retry", null) : new Fetch("ok", page);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or JsonException) { return new Fetch("retry", null); }
    }

    private static async Task<string> AccessTokenAsync(ServiceKey key, CancellationToken deadline)
    {
        var now = DateTimeOffset.UtcNow;
        if (cachedToken != null && now < cachedUntil) return cachedToken;
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
                { ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = SignJwt(key, now) })
        };
        using var response = await Http.SendAsync(request, deadline);
        // 400(잘못된 키·서명)과 401·403은 권한 문제로, 그 밖은 일시 실패로 본다.
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("token_" + (int)response.StatusCode);
        var body = JObject.Parse(await response.Content.ReadAsStringAsync(deadline));
        string token = Text(body["access_token"]);
        if (string.IsNullOrEmpty(token)) return null;
        long seconds = body["expires_in"]?.Type == JTokenType.Integer ? (long)body["expires_in"] : 3600;
        cachedToken = token;
        cachedUntil = now.AddSeconds(Math.Max(0, seconds - 60));
        return token;
    }

    internal static string Classify(HttpStatusCode code) => code switch
    {
        HttpStatusCode.OK => "ok",
        // 쪽 토큰이 무효이거나 시작 시각이 30일보다 오래됐다. 구간을 새로 잡아야 한다.
        HttpStatusCode.BadRequest => "invalid",
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "auth",
        HttpStatusCode.TooManyRequests => "throttled",
        _ => "retry"
    };

    /// <summary>응답 한 쪽을 영수증 ID·주문 해시로 바꾼다. 원본 구매 토큰과 주문 번호는 남기지 않는다. 형식이 다른 응답은 null.</summary>
    internal static Page ParsePage(JObject body)
    {
        if (body == null) return null;
        var list = body["voidedPurchases"];
        if (list != null && list.Type != JTokenType.Array) return null;
        var entries = new List<Entry>();
        int skipped = 0;
        foreach (var token in (list as JArray) ?? new JArray())
        {
            var item = token as JObject;
            string purchaseToken = Text(item?["purchaseToken"]), orderId = Text(item?["orderId"]);
            // voidedQuantity는 부분 수량 환불 때만 온다. 수량 1 상품만 팔므로 오면 자동 회수하지 않는다.
            if (string.IsNullOrEmpty(purchaseToken) || string.IsNullOrEmpty(orderId) || item["voidedQuantity"] != null)
            {
                skipped++;
                continue;
            }
            entries.Add(new Entry(GoogleReceipt.ReceiptIdForToken(purchaseToken), GoogleReceipt.Hash(orderId)));
        }
        return new Page(entries, Text((body["tokenPagination"] as JObject)?["nextPageToken"]), skipped);
    }

    private static string Text(JToken token) => token?.Type == JTokenType.String ? (string)token : null;
}
