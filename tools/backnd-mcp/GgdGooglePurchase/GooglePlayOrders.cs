using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Auth.OAuth2;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal sealed class GooglePlayOrders(HttpClient http, Func<CancellationToken, Task<string>> getAccessToken,
    CancellationToken deadline = default)
{
    private const string Scope = "https://www.googleapis.com/auth/androidpublisher";
    private const string BaseUrl = "https://androidpublisher.googleapis.com/androidpublisher/v3/applications/";
    private static readonly HttpClient Publisher = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(6) };

    internal static GooglePlayOrders ForDev(CancellationToken deadline) => new(Publisher, async token =>
    {
        var credential = await GoogleCredential.GetApplicationDefaultAsync(token);
        return await ((ITokenAccess)credential.CreateScoped(Scope)).GetAccessTokenForRequestAsync(cancellationToken: token);
    }, deadline);

    internal sealed record Order(DateTimeOffset CompletedAt, bool Acknowledged, bool Consumed, bool Voided);

    internal async Task<(string Status, Order Order)> GetAsync(GoogleReceipt receipt, string owner)
    {
        try
        {
            string endpoint = BaseUrl + GoogleReceipt.PackageName + "/purchases/productsv2/tokens/" + Uri.EscapeDataString(receipt.PurchaseToken);
            using var response = await SendAsync(HttpMethod.Get, endpoint);
            if (!response.IsSuccessStatusCode) return (Failure(response.StatusCode), null);
            string body = await response.Content.ReadAsStringAsync();
            return Read(JObject.Parse(body, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error }), receipt, owner);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException)
        {
            return ("retry", null);
        }
    }

    internal static (string Status, Order Order) Read(JObject data, GoogleReceipt receipt, string owner)
    {
        if ((string)data["obfuscatedExternalAccountId"] != GoogleReceipt.Hash(owner) ||
            data["orderId"]?.Type != JTokenType.String || GoogleReceipt.Hash((string)data["orderId"]) != receipt.OrderHash ||
            data["testPurchaseContext"] is not JObject test || (string)test["fopType"] != "TEST" ||
            data["productLineItem"] is not JArray items || items.Count != 1 || items[0] is not JObject item ||
            (string)item["productId"] != receipt.ProductId)
            return ("review_required", null);

        if (data["purchaseStateContext"] is not JObject context) return ("review_required", null);
        string state = (string)context["purchaseState"];
        if (state == "PENDING") return ("purchase_pending", null);
        if (state == "CANCELLED") return (null, new Order(default, false, false, true));
        if (state != "PURCHASED" || item["productOfferDetails"] is not JObject offer ||
            !JToken.DeepEquals(offer["quantity"], new JValue(1)) ||
            !DateTimeOffset.TryParse((string)data["purchaseCompletionTime"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var completedAt))
            return ("review_required", null);

        if (JToken.DeepEquals(offer["refundableQuantity"], new JValue(0))) return (null, new Order(completedAt, false, false, true));
        if (!JToken.DeepEquals(offer["refundableQuantity"], new JValue(1))) return ("review_required", null);
        string ack = (string)data["acknowledgementState"];
        string consumption = (string)offer["consumptionState"];
        if (ack is not ("ACKNOWLEDGEMENT_STATE_PENDING" or "ACKNOWLEDGEMENT_STATE_ACKNOWLEDGED") ||
            consumption is not ("CONSUMPTION_STATE_YET_TO_BE_CONSUMED" or "CONSUMPTION_STATE_CONSUMED"))
            return ("review_required", null);
        return (null, new Order(completedAt, ack == "ACKNOWLEDGEMENT_STATE_ACKNOWLEDGED",
            consumption == "CONSUMPTION_STATE_CONSUMED", false));
    }

    internal async Task<string> FinalizeAsync(GoogleReceipt receipt, string owner, Order order)
    {
        bool consume = receipt.ProductId != "remove_ads";
        bool IsFinalized(Order observed) => consume ? observed.Consumed : observed.Acknowledged;
        if (order.Voided) return "purchase_voided";
        if (IsFinalized(order)) return "qa_play_finalized";
        if (deadline.IsCancellationRequested) return "finalization_pending";
        string endpoint = BaseUrl + GoogleReceipt.PackageName + "/purchases/products/" + Uri.EscapeDataString(receipt.ProductId)
            + "/tokens/" + Uri.EscapeDataString(receipt.PurchaseToken) + (consume ? ":consume" : ":acknowledge");
        try
        {
            using var response = await SendAsync(HttpMethod.Post, endpoint, emptyJson: !consume);
            if (response.IsSuccessStatusCode) return "qa_play_finalized";
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) return "play_permission_denied";
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException) { }

        // A POST can take effect even when its response is lost. Re-read Play before the next retry.
        if (deadline.IsCancellationRequested) return "finalization_pending";
        var (status, refreshed) = await GetAsync(receipt, owner);
        if (status != null) return status;
        if (refreshed.Voided) return "purchase_voided";
        return IsFinalized(refreshed) ? "qa_play_finalized" : "finalization_pending";
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string endpoint, bool emptyJson = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        timeout.Token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await getAccessToken(timeout.Token));
        if (emptyJson) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return await http.SendAsync(request, timeout.Token);
    }

    private static string Failure(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "play_permission_denied",
        HttpStatusCode.NotFound or HttpStatusCode.Gone => "review_required",
        _ => "retry"
    };
}
