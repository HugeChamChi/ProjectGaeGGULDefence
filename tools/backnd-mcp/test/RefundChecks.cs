using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

internal static class RefundChecks
{
    internal static async Task RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        var t0 = DateTimeOffset.Parse("2026-12-26T03:00:00Z"); // KST 12:00 → 영업일 2026-12-26
        const long Day = 24L * 3600 * 1000;
        // 실제 DB처럼 읽은 시점의 사본을 돌려준다.
        static IapPurchase Copy(IapPurchase r) => r == null ? null : new IapPurchase { ReceiptId = r.ReceiptId, Owner = r.Owner,
            PurchaseState = r.PurchaseState, OrderHash = r.OrderHash, ProductId = r.ProductId, GrantPayload = r.GrantPayload };
        static IapRefund.PurchaseAccess Access(EconomyChecks.Store s, Func<IapPurchase, Task<bool>> voidUngranted = null) => new(
            id => Task.FromResult(Copy(s.Purchases.GetValueOrDefault(id))),
            (who, excluded) => Task.FromResult(s.Purchases.Values.Any(x => x.Owner == who && x.ReceiptId != excluded && x.PurchaseState == "granted"
                && IapPurchase.TryParseGrantPayload(x.GrantPayload, out _, out _, out _, out bool ads) && ads)),
            voidUngranted ?? (p =>
            {
                var row = s.Purchases[p.ReceiptId];
                if (row.Owner != p.Owner || row.PurchaseState != p.PurchaseState) return Task.FromResult(false);
                row.PurchaseState = "voided"; return Task.FromResult(true);
            }));
        static IapRefund.SyncStorage Storage(SyncRow box) => new(
            () => Task.FromResult(box.Row),
            row => { if (box.Row != null) return Task.FromResult(false); box.Row = row; return Task.FromResult(true); },
            (expected, row) => { if (box.Row == null || box.Row.Revision != expected) return Task.FromResult(false); box.Row = row; return Task.FromResult(true); });
        static GooglePlayVoided.Fetch Ok(string next, params GooglePlayVoided.Entry[] entries) => new("ok", new GooglePlayVoided.Page(entries, next, 0));

        // ── Google 응답 파싱: 원본 토큰·주문 번호 대신 영수증 ID·주문 해시만 남긴다.
        var parsed = GooglePlayVoided.ParsePage(JObject.Parse(@"{""voidedPurchases"":[
            {""purchaseToken"":""tok-1"",""orderId"":""GPA.1"",""voidedSource"":2,""voidedReason"":8},
            {""purchaseToken"":""tok-2"",""orderId"":""GPA.2"",""voidedReason"":7},
            {""purchaseToken"":""tok-3"",""orderId"":""GPA.3"",""voidedQuantity"":1},
            {""purchaseToken"":5,""orderId"":""GPA.4""}, {""orderId"":""GPA.5""}, ""text"", [1]],
            ""tokenPagination"":{""nextPageToken"":""next-1""}}"));
        Check(parsed.Entries.Count == 2 && parsed.Entries[0] == new GooglePlayVoided.Entry(GoogleReceipt.ReceiptIdForToken("tok-1"), GoogleReceipt.Hash("GPA.1"))
            && parsed.Entries[1].ReceiptId == GoogleReceipt.ReceiptIdForToken("tok-2") && parsed.Skipped == 5 && parsed.NextPageToken == "next-1",
            "Any voided reason is read; partial-quantity and malformed items are skipped and counted");
        Check(GooglePlayVoided.ParsePage(new JObject()) is { Entries.Count: 0, NextPageToken: null }, "An empty response is an empty last page");
        Check(GooglePlayVoided.ParsePage(new JObject { ["voidedPurchases"] = "x" }) == null
            && GooglePlayVoided.ParsePage(new JObject { ["tokenPagination"] = "x" }) is { NextPageToken: null }, "A malformed list is not treated as empty");
        Check(GoogleReceipt.ReceiptIdForToken("tok-1") == "GooglePlay:" + GoogleReceipt.Hash("tok-1"), "Receipt IDs match the purchase path");
        Check(GooglePlayVoided.Classify(System.Net.HttpStatusCode.Forbidden) == "auth" && GooglePlayVoided.Classify(System.Net.HttpStatusCode.TooManyRequests) == "throttled"
            && GooglePlayVoided.Classify(System.Net.HttpStatusCode.BadGateway) == "retry" && GooglePlayVoided.Classify(System.Net.HttpStatusCode.BadRequest) == "invalid",
            "HTTP failures are classified for the retry delay");

        // ── 서비스 계정 키와 JWT.
        using (var rsa = System.Security.Cryptography.RSA.Create(2048))
        {
            string pem = rsa.ExportPkcs8PrivateKeyPem();
            Stream Json(object o) => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(JObject.FromObject(o).ToString()));
            var key = GooglePlayVoided.ReadKey(Json(new { type = "service_account", client_email = "a@b.iam.gserviceaccount.com", private_key = pem, private_key_id = "kid-1" }));
            Check(key != null && key.Email == "a@b.iam.gserviceaccount.com" && key.KeyId == "kid-1", "A service account file is read");
            Check(GooglePlayVoided.ReadKey(Json(new { type = "authorized_user", client_email = "a", private_key = pem })) == null
                && GooglePlayVoided.ReadKey(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("not json"))) == null
                && GooglePlayVoided.ReadKey(Json(new { type = "service_account", client_email = "a", private_key = "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----" })) == null,
                "Other files or a broken private key disable the sync instead of failing every day");
            string[] jwt = GooglePlayVoided.SignJwt(key, t0).Split('.');
            static byte[] Decode(string part) => Convert.FromBase64String(part.Replace('-', '+').Replace('_', '/').PadRight(part.Length + (4 - part.Length % 4) % 4, '='));
            var header = JObject.Parse(System.Text.Encoding.UTF8.GetString(Decode(jwt[0])));
            var claims = JObject.Parse(System.Text.Encoding.UTF8.GetString(Decode(jwt[1])));
            Check(jwt.Length == 3 && (string)header["alg"] == "RS256" && (string)header["kid"] == "kid-1"
                && (string)claims["iss"] == key.Email && (string)claims["scope"] == "https://www.googleapis.com/auth/androidpublisher"
                && (string)claims["aud"] == "https://oauth2.googleapis.com/token" && (long)claims["iat"] == t0.ToUnixTimeSeconds() && (long)claims["exp"] == t0.ToUnixTimeSeconds() + 3600
                && rsa.VerifyData(System.Text.Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), Decode(jwt[2]),
                    System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1),
                "The OAuth assertion is an RS256 JWT signed by the service account key");
        }

        // ── 전역 대조: 원구매 계정이 접속하지 않아도 결제 소유 계정으로 회수한다.
        const string buyer = "buyer-account";
        var store = new EconomyChecks.Store();
        var service = new EconomyService(store);
        string orderA = "GPA.1111", orderB = "GPA.2222", orderC = "GPA.3333";
        IapPurchase Grantable(EconomyChecks.Store s, string id, string order, int diamond, bool ads, string who = buyer)
        {
            s.Verified(id, who);
            var row = s.Purchases[id];
            row.OrderHash = GoogleReceipt.Hash(order); row.ProductId = "p-" + id;
            row.GrantPayload = IapPurchase.SerializeGrantPayload(diamond, 0, 0, ads);
            return Copy(row);
        }
        var a = Grantable(store, "receipt-a", orderA, 500, false);
        var b = Grantable(store, "receipt-b", orderB, 0, true);
        Check((string)(await service.CommitAsync(buyer, new EconomyPlan("grant-a", "google_purchase", "a", Diamond: 500, Purchase: a), true))["status"] == "committed", "seed a");
        Check((string)(await service.CommitAsync(buyer, new EconomyPlan("grant-b", "google_purchase", "b", UnlockRemoveAds: true, Purchase: b)))["status"] == "committed", "seed b");
        // 다이아 400을 써서 100만 남긴다.
        Check((string)(await service.CommitAsync(buyer, new EconomyPlan("spend", "shop_exchange", "s", Diamond: -400)))["status"] == "committed", "spend");
        // 지급 전 환불(verified) 행.
        Grantable(store, "receipt-c", orderC, 300, false);

        var entryA = new GooglePlayVoided.Entry("receipt-a", GoogleReceipt.Hash(orderA));
        var list = new[] { entryA, new GooglePlayVoided.Entry("receipt-b", GoogleReceipt.Hash(orderB)),
            new GooglePlayVoided.Entry("receipt-c", GoogleReceipt.Hash(orderC)),
            new GooglePlayVoided.Entry("receipt-other-env", GoogleReceipt.Hash("GPA.x")), // 다른 환경·서버 이전 결제
            new GooglePlayVoided.Entry("receipt-a", GoogleReceipt.Hash("GPA.forged")) };  // 같은 토큰, 다른 주문
        var box = new SyncRow();
        var calls = new List<(long Start, long End, string Page)>();
        Func<long, long, string, Task<GooglePlayVoided.Fetch>> fetch = (start, end, page) =>
        {
            calls.Add((start, end, page));
            return Task.FromResult(page == null ? Ok("p2", list[..3]) : Ok(null, list[3..]));
        };
        var report = await IapRefund.SyncAsync(service, "DEV", Access(store), Storage(box), fetch, () => t0);
        var wallet = await store.ReadState(buyer);
        Check(report is { Status: "done", Seen: 5, Revoked: 2, Voided: 1, Missing: 1, Mismatch: 1, Failed: 0 } && calls.Count == 2 && calls[1].Page == "p2",
            "Every page is read; granted rows are revoked, ungranted ones voided, unknown or forged ones left alone");
        Check(wallet.Diamond == -400 && !wallet.RemoveAds, "Spent diamonds stay as a negative balance and remove-ads is revoked");
        Check(store.Purchases["receipt-a"].PurchaseState == "revoked" && store.Purchases["receipt-b"].PurchaseState == "revoked"
            && store.Purchases["receipt-c"].PurchaseState == "voided", "Purchase rows record the refund");
        Check(calls[0].End == t0.ToUnixTimeMilliseconds() - 60_000 && calls[0].Start == t0.ToUnixTimeMilliseconds() - 28 * Day && calls[1] == (calls[0].Start, calls[0].End, "p2"),
            "The first query window is the last 28 days up to a minute ago and stays fixed across pages");
        Check(report.Review == "receipt-a", "Forged or unmatched receipts are listed by hashed receipt ID for review");
        var progress = IapRefund.ReadState(box.Row.Result);
        Check(box.Row.Owner == IapRefund.SyncOwner && box.Row.Key == IapRefund.SyncKey("DEV") && box.Row.ExpiresAt == 0 && box.Row.Outcome == "done"
            && progress.Done == "2026-12-26" && progress.Start == 0 && progress.Lease == 0 && !box.Row.Result.Contains("GPA"),
            "One permanent progress row per environment records the finished day without raw order IDs");
        Check(IapRefund.SyncKey("DEV") != IapRefund.SyncKey("LIVE"), "DEV and LIVE keep separate progress");

        calls.Clear();
        Check((await IapRefund.SyncAsync(service, "DEV", Access(store), Storage(box), fetch, () => t0.AddHours(10))).Status == "done_today" && calls.Count == 0,
            "The same business day does not ask Google again");
        var nextDay = await IapRefund.SyncAsync(service, "DEV", Access(store), Storage(box), fetch, () => t0.AddDays(1));
        Check(nextDay is { Status: "done", Revoked: 0, Voided: 0 } && (await store.ReadState(buyer)).Diamond == -400,
            "05:00 KST starts a new pass; a repeated list never revokes twice");
        Check(calls[0].Start == t0.ToUnixTimeMilliseconds() - 60_000 - 3 * Day && calls[0].End == t0.AddDays(1).ToUnixTimeMilliseconds() - 60_000,
            "Later passes start three days before the last finished pass so the list stays short");
        calls.Clear();
        await IapRefund.SyncAsync(service, "DEV", Access(store), Storage(box), fetch, () => t0.AddDays(40));
        Check(calls[0].Start == t0.AddDays(40).ToUnixTimeMilliseconds() - 28 * Day, "After a long gap the window is capped at 28 days");
        calls.Clear();
        await IapRefund.SyncAsync(service, "DEV", Access(store), Storage(box), fetch, () => t0.AddDays(46));
        await IapRefund.SyncAsync(service, "DEV", Access(store), Storage(box), fetch, () => t0.AddDays(47));
        Check(calls[0].Start == t0.AddDays(40).ToUnixTimeMilliseconds() - 60_000 - 3 * Day && calls[2].Start == t0.AddDays(47).ToUnixTimeMilliseconds() - 28 * Day,
            "Seven days after the last full pass the whole 28 days are checked again");

        // 지급 전 환불을 막으려는 사이 지급이 끝나면 다시 읽어 회수한다.
        var store3 = new EconomyChecks.Store();
        var service3 = new EconomyService(store3);
        Check((string)(await service3.CommitAsync(buyer, new EconomyPlan("open", "open", "o"), true))["status"] == "committed", "seed wallet 3");
        var race = Grantable(store3, "race", "GPA.race", 70, false);
        bool flipped = false;
        var raced = await IapRefund.RevokeAsync(service3, "DEV", Access(store3, async p =>
        {
            if (flipped) return false;
            flipped = true;
            // 다른 호출이 먼저 지급을 끝냈다.
            await service3.CommitAsync(buyer, new EconomyPlan("grant-race", "google_purchase", "r", Diamond: 70, Purchase: race), true);
            return false;
        }), new GooglePlayVoided.Entry("race", GoogleReceipt.Hash("GPA.race")));
        Check(raced == "revoked" && store3.Purchases["race"].PurchaseState == "revoked" && (await store3.ReadState(buyer)).Diamond == 0,
            "A grant racing the void is revoked on the re-read");

        // 다른 결제가 광고 제거를 주고 있으면 유지한다. 지갑이 없는 계정은 자동 회수하지 않는다.
        var p1 = new IapPurchase { ReceiptId = "x1", Owner = buyer, PurchaseState = "granted", GrantPayload = IapPurchase.SerializeGrantPayload(0, 0, 0, true) };
        Check(IapRefund.Plan(p1, "DEV", otherRemoveAds: true).RevokeRemoveAds == false
            && IapRefund.Plan(p1, "DEV", otherRemoveAds: false).RevokeRemoveAds, "Remove-ads kept when another payment still grants it");
        Check(IapRefund.Plan(new IapPurchase { ReceiptId = "bad", GrantPayload = "{}" }, "DEV", false) == null, "Unreadable payload is not revoked");
        var store7 = new EconomyChecks.Store();
        var service7 = new EconomyService(store7);
        var keep1 = Grantable(store7, "keep-1", "GPA.k1", 0, true);
        var keep2 = Grantable(store7, "keep-2", "GPA.k2", 0, true);
        Check((string)(await service7.CommitAsync(buyer, new EconomyPlan("g1", "google_purchase", "1", UnlockRemoveAds: true, Purchase: keep1), true))["status"] == "committed"
            && (string)(await service7.CommitAsync(buyer, new EconomyPlan("g2", "google_purchase", "2", UnlockRemoveAds: true, Purchase: keep2)))["status"] == "committed", "seed keep");
        Check(await IapRefund.RevokeAsync(service7, "DEV", Access(store7), new GooglePlayVoided.Entry("keep-1", GoogleReceipt.Hash("GPA.k1"))) == "revoked"
            && (await store7.ReadState(buyer)).RemoveAds, "The owner's other remove-ads payment keeps remove-ads");
        Grantable(store7, "orphan", "GPA.o", 10, false, "deleted-account");
        store7.Purchases["orphan"].PurchaseState = "granted";
        Check(await IapRefund.RevokeAsync(service7, "DEV", Access(store7), new GooglePlayVoided.Entry("orphan", GoogleReceipt.Hash("GPA.o"))) == "mismatch",
            "A payment whose wallet is gone is left for review instead of retrying forever");

        // ── 시간이 모자라면 위치를 저장하고 다음 요청이 이어 간다.
        var store8 = new EconomyChecks.Store();
        var service8 = new EconomyService(store8);
        var seeded = new List<GooglePlayVoided.Entry>();
        for (int i = 0; i < 3; i++)
        {
            var p = Grantable(store8, "slow-" + i, "GPA.s" + i, 10, false);
            Check((string)(await service8.CommitAsync(buyer, new EconomyPlan("gs" + i, "google_purchase", "s" + i, Diamond: 10, Purchase: p), true))["status"] == "committed", "seed slow " + i);
            seeded.Add(new GooglePlayVoided.Entry("slow-" + i, GoogleReceipt.Hash("GPA.s" + i)));
        }
        var box8 = new SyncRow();
        var calls8 = new List<(long Start, long End, string Page)>();
        Func<long, long, string, Task<GooglePlayVoided.Fetch>> fetch8 = (start, end, page) =>
        {
            calls8.Add((start, end, page));
            return Task.FromResult(Ok(null, seeded.ToArray()));
        };
        int ticks = 0;
        // 첫 시각 뒤로는 이미 예산을 넘긴 시계: 그래도 받은 쪽에서 한 건은 처리한다.
        var partial = await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box8), fetch8, () => ticks++ < 2 ? t0 : t0.AddSeconds(3));
        var saved = IapRefund.ReadState(box8.Row.Result);
        Check(partial is { Status: "partial", Revoked: 1 } && saved.Index == 1 && saved.Next == t0.AddMinutes(1).ToUnixTimeMilliseconds() && saved.Lease == 0
            && saved.Done == null && box8.Row.Outcome == "pending", "Out of time: one entry is still handled, the position is saved and the day is not marked done");
        Check((await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box8), fetch8, () => t0.AddSeconds(30))).Status == "waiting",
            "The next attempt waits a minute");
        var resumed = await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box8), fetch8, () => t0.AddMinutes(2));
        Check(resumed is { Status: "done", Seen: 2, Revoked: 2 } && calls8[1].Start == calls8[0].Start && calls8[1].End == calls8[0].End
            && (await store8.ReadState(buyer)).Diamond == 0, "The next request resumes the same window from the saved position");

        // ── 실패는 그날을 끝내지 않고 간격을 두고 다시 시도한다.
        var box9 = new SyncRow();
        string failWith = "auth";
        Func<long, long, string, Task<GooglePlayVoided.Fetch>> failing = (_, _, _) => Task.FromResult(new GooglePlayVoided.Fetch(failWith, null));
        var authFail = await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box9), failing, () => t0);
        var failed9 = IapRefund.ReadState(box9.Row.Result);
        Check(authFail.Status == "auth" && failed9.Fails == 1 && failed9.Next == t0.AddHours(6).ToUnixTimeMilliseconds() && failed9.Done == null && failed9.Lease == 0,
            "A permission failure waits six hours");
        failWith = "retry";
        await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box9), failing, () => t0.AddHours(7));
        Check(IapRefund.ReadState(box9.Row.Result).Next == t0.AddHours(7).AddMinutes(15).ToUnixTimeMilliseconds(), "Temporary failures back off 5, 15, 45, 60 minutes");
        Check(IapRefund.RetryDelayMs("retry", 1) == 300_000 && IapRefund.RetryDelayMs("retry", 3) == 2_700_000 && IapRefund.RetryDelayMs("retry", 9) == 3_600_000
            && IapRefund.RetryDelayMs("throttled", 1) == 3_600_000, "Retry delays");
        Func<long, long, string, Task<GooglePlayVoided.Fetch>> throwing = (_, _, _) => throw new InvalidOperationException("db");
        Check((await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(new SyncRow()), throwing, () => t0)).Status == "error",
            "An exception is recorded as a failure, not a finished day");

        // ── 쪽을 넘길 시간이 없으면 다음 쪽 토큰을 저장하고 다음 요청이 그 쪽부터 받는다.
        var box11 = new SyncRow();
        var calls11 = new List<(long Start, long End, string Page)>();
        Func<long, long, string, Task<GooglePlayVoided.Fetch>> paged = (start, end, page) =>
        {
            calls11.Add((start, end, page));
            return Task.FromResult(page == null ? Ok("p2", seeded[0]) : Ok(null, seeded[1], seeded[2]));
        };
        int ticks11 = 0;
        Check((await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box11), paged, () => ticks11++ < 1 ? t0 : t0.AddSeconds(1))).Status == "partial"
            && IapRefund.ReadState(box11.Row.Result) is { Page: "p2", Index: 0 } && calls11.Count == 1,
            "The next page is not fetched when less than the fetch timeout is left");
        Check((await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box11), paged, () => t0.AddMinutes(2))) is { Status: "done", Seen: 2 }
            && calls11[1] == (calls11[0].Start, calls11[0].End, "p2"), "The next request resumes from the saved page token");

        // ── 일부 회수가 실패한 채 중간 저장해도 실패는 남는다. 실패한 채로는 그날을 끝내지 않고 같은 시작점부터 다시 대조한다.
        var store12 = new EconomyChecks.Store();
        var service12 = new EconomyService(store12);
        Grantable(store12, "stuck", "GPA.stuck", 10, false);
        var p12 = Grantable(store12, "fine", "GPA.fine", 10, false);
        Check((string)(await service12.CommitAsync(buyer, new EconomyPlan("g12", "google_purchase", "f", Diamond: 10, Purchase: p12), true))["status"] == "committed", "seed 12");
        var list12 = new[] { new GooglePlayVoided.Entry("stuck", GoogleReceipt.Hash("GPA.stuck")), new GooglePlayVoided.Entry("fine", GoogleReceipt.Hash("GPA.fine")) };
        var box12 = new SyncRow();
        var starts12 = new List<long>();
        Func<long, long, string, Task<GooglePlayVoided.Fetch>> fetch12 = (start, _, _) => { starts12.Add(start); return Task.FromResult(Ok(null, list12)); };
        bool voidWorks = false;
        var access12 = Access(store12, p => voidWorks ? Access(store12).VoidUngranted(p) : Task.FromResult(false));
        int ticks12 = 0;
        var first12 = await IapRefund.SyncAsync(service12, "DEV", access12, Storage(box12), fetch12, () => ticks12++ < 2 ? t0 : t0.AddSeconds(3));
        Check(first12 is { Status: "partial", Failed: 1, Review: "stuck" } && IapRefund.ReadState(box12.Row.Result).Failed, "A failure before a partial save is kept");
        var second12 = await IapRefund.SyncAsync(service12, "DEV", access12, Storage(box12), fetch12, () => t0.AddMinutes(2));
        var state12 = IapRefund.ReadState(box12.Row.Result);
        Check(second12 is { Status: "retry", Revoked: 1 } && state12.Done == null && state12.Start == 0 && state12.Since == 0
            && state12.Next == t0.AddMinutes(7).ToUnixTimeMilliseconds(), "Finishing the list after an earlier failure does not finish the day");
        voidWorks = true;
        var third12 = await IapRefund.SyncAsync(service12, "DEV", access12, Storage(box12), fetch12, () => t0.AddMinutes(8));
        Check(third12 is { Status: "done", Voided: 1 } && starts12[2] == t0.AddMinutes(8).ToUnixTimeMilliseconds() - 28 * Day
            && store12.Purchases["stuck"].PurchaseState == "voided", "The retry scans the same range again and then finishes");

        // ── 조회 실패는 위치를 그대로 두고, 400(쪽 토큰·시작 시각 거절)만 구간을 새로 잡는다. 첫 쪽의 시작 시각이 너무 오래되면 새로 잡는다.
        var box13 = new SyncRow { Row = new EconomyOperation { Key = IapRefund.SyncKey("DEV"), Owner = IapRefund.SyncOwner, Revision = 3,
            Result = JObject.FromObject(new IapRefund.SyncState { Start = t0.ToUnixTimeMilliseconds() - 20 * Day, End = t0.ToUnixTimeMilliseconds() - Day, Page = "p9", Index = 4 }).ToString() } };
        string fail13 = "retry";
        var seen13 = new List<(long Start, string Page)>();
        Func<long, long, string, Task<GooglePlayVoided.Fetch>> fetch13 = (start, _, page) => { seen13.Add((start, page)); return Task.FromResult(new GooglePlayVoided.Fetch(fail13, null)); };
        await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box13), fetch13, () => t0);
        Check(seen13[0].Page == "p9" && IapRefund.ReadState(box13.Row.Result) is { Page: "p9", Index: 4, Fails: 1 } && box13.Row.Revision == 5,
            "A temporary failure keeps the page and position, even for a window older than a day");
        fail13 = "invalid";
        await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box13), fetch13, () => t0.AddHours(1));
        await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box13), fetch13, () => t0.AddHours(2));
        Check(seen13[1].Page == "p9" && seen13[2] == (t0.AddHours(2).ToUnixTimeMilliseconds() - 28 * Day, null), "A rejected page token starts a new window");
        var box14 = new SyncRow { Row = new EconomyOperation { Key = IapRefund.SyncKey("DEV"), Owner = IapRefund.SyncOwner,
            Result = JObject.FromObject(new IapRefund.SyncState { Start = t0.ToUnixTimeMilliseconds() - 29 * Day - 1, End = t0.ToUnixTimeMilliseconds() - Day, Index = 2 }).ToString() } };
        var seen14 = new List<long>();
        await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box14), (start, _, _) => { seen14.Add(start); return Task.FromResult(Ok(null)); }, () => t0);
        Check(seen14[0] == t0.ToUnixTimeMilliseconds() - 28 * Day, "A first page whose start would be over 29 days old is asked again with a new window");
        long since18 = t0.ToUnixTimeMilliseconds() - 2 * Day;
        var box18 = new SyncRow { Row = new EconomyOperation { Key = IapRefund.SyncKey("DEV"), Owner = IapRefund.SyncOwner,
            Result = JObject.FromObject(new IapRefund.SyncState { Start = t0.ToUnixTimeMilliseconds() - 29 * Day - 1, End = t0.ToUnixTimeMilliseconds() - Day, Index = 7,
                Full = true, Since = since18 }).ToString() } };
        var seen18 = new List<long>();
        await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box18), (start, _, _) => { seen18.Add(start); return Task.FromResult(Ok(null)); }, () => t0);
        Check(seen18[0] == since18 - 3 * Day && IapRefund.ReadState(box18.Row.Result) is { Since: > 0, FullAt: > 0 } s18 && s18.FullAt == t0.ToUnixTimeMilliseconds() && !s18.Full,
            "An unfinished full pass is postponed a week and the short pass keeps going");

        // ── 한 건의 예외는 실패로 세고 다음 항목으로 넘어간다. 같은 쪽 토큰을 되풀이하면 구간을 새로 잡는다.
        // 진행 행 조회·선점만으로 예산을 넘기면 목록을 부르지 않는다.
        var store15 = new EconomyChecks.Store();
        var service15 = new EconomyService(store15);
        var p15 = Grantable(store15, "after-boom", "GPA.ab", 10, false);
        Check((string)(await service15.CommitAsync(buyer, new EconomyPlan("g15", "google_purchase", "ab", Diamond: 10, Purchase: p15), true))["status"] == "committed", "seed 15");
        var base15 = Access(store15);
        var access15 = new IapRefund.PurchaseAccess(id => id == "boom" ? Task.FromException<IapPurchase>(new InvalidOperationException("broken row")) : base15.Find(id),
            base15.OtherRemoveAds, base15.VoidUngranted);
        var boom = await IapRefund.SyncAsync(service15, "DEV", access15, Storage(new SyncRow()),
            (_, _, _) => Task.FromResult(Ok(null, new GooglePlayVoided.Entry("boom", "h"), new GooglePlayVoided.Entry("after-boom", GoogleReceipt.Hash("GPA.ab")))), () => t0);
        Check(boom is { Status: "retry", Failed: 1, Revoked: 1, Review: "boom" } && store15.Purchases["after-boom"].PurchaseState == "revoked",
            "An entry that throws is counted as failed and the rest of the list is still revoked");
        var box16 = new SyncRow();
        var pages16 = new List<string>();
        var repeat16 = await IapRefund.SyncAsync(service15, "DEV", base15, Storage(box16), (_, _, page) => { pages16.Add(page); return Task.FromResult(Ok("same")); }, () => t0);
        Check(repeat16.Status == "invalid" && pages16.SequenceEqual(new[] { null, "same" }) && IapRefund.ReadState(box16.Row.Result).Start == 0,
            "A page token that repeats itself starts a new window");
        int fetches17 = 0, ticks17 = 0;
        var slowDb = await IapRefund.SyncAsync(service15, "DEV", base15, Storage(new SyncRow()), (_, _, _) => { fetches17++; return Task.FromResult(Ok(null)); },
            () => ticks17++ == 0 ? t0 : t0.AddSeconds(3));
        Check(slowDb.Status == "partial" && fetches17 == 0, "Slow progress-row reads skip the Google call for this request");

        // ── 동시 실행: 진행 행 선점은 한 요청만 성공한다. 선점이 끝나지 않고 멈춘 행은 만료 뒤 다른 요청이 넘겨받는다.
        var box10 = new SyncRow();
        var hold = new TaskCompletionSource<GooglePlayVoided.Fetch>();
        var first = IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box10), (_, _, _) => hold.Task, () => t0);
        Check((await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(box10), fetch8, () => t0.AddSeconds(5))).Status == "busy",
            "A second request while the first holds the lease does nothing");
        var stale = box10.Row;
        var staleStorage = new IapRefund.SyncStorage(() => Task.FromResult(stale), Storage(box10).Insert, Storage(box10).Update);
        box10.Row = new EconomyOperation { Key = stale.Key, Owner = stale.Owner, Action = stale.Action, InputHash = stale.InputHash, Outcome = stale.Outcome,
            Result = stale.Result.Replace("\"Lease\":" + IapRefund.ReadState(stale.Result).Lease, "\"Lease\":0"), Revision = stale.Revision + 1, CommittedAt = stale.CommittedAt };
        Check((await IapRefund.SyncAsync(service8, "DEV", Access(store8), staleStorage, fetch8, () => t0.AddMinutes(1))).Status == "busy",
            "A request holding a stale revision cannot take over");
        hold.SetResult(Ok(null));
        Check((await first).Status == "lost", "The original request does not overwrite a newer revision");
        var crashed = new SyncRow { Row = box10.Row };
        crashed.Row.Result = JObject.FromObject(new IapRefund.SyncState { Start = t0.ToUnixTimeMilliseconds() - 1000, End = t0.ToUnixTimeMilliseconds(),
            Index = 1, Lease = t0.AddSeconds(30).ToUnixTimeMilliseconds() }).ToString();
        Check((await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(crashed), fetch8, () => t0.AddSeconds(20))).Status == "busy"
            && (await IapRefund.SyncAsync(service8, "DEV", Access(store8), Storage(crashed), fetch8, () => t0.AddSeconds(31))).Status == "done",
            "A lease left by a killed function expires after 30 seconds");

        // ── 다른 게임 계정에서 복구한 광고 제거: 원구매 결제 행이 회수·무효면 복구분도 회수한다.
        const string restorer = "restore-account";
        var store6 = new EconomyChecks.Store();
        var service6 = new EconomyService(store6);
        Check((string)(await service6.CommitAsync(restorer, new EconomyPlan("open", "open", "o"), true))["status"] == "committed", "seed restorer");
        Check((string)(await service6.CommitAsync(restorer, new EconomyPlan("restore-6", "remove_ads_restore", "r", UnlockRemoveAds: true)))["status"] == "committed",
            "seed restore");
        var buyerRows = new Dictionary<string, IapPurchase>
        {
            ["receipt-live"] = new IapPurchase { ReceiptId = "receipt-live", Owner = "original-buyer", PurchaseState = "granted" },
            ["receipt-gone"] = new IapPurchase { ReceiptId = "receipt-gone", Owner = "original-buyer", PurchaseState = "revoked" },
            ["receipt-void"] = new IapPurchase { ReceiptId = "receipt-void", Owner = "original-buyer", PurchaseState = "voided" },
        };
        bool restorerPays = false;
        Task Restore(params string[] restored) => IapRefund.RevokeRestoredAsync(service6, restorer, "DEV", restored,
            id => Task.FromResult(buyerRows.GetValueOrDefault(id)), (who, excluded) => Task.FromResult(who == restorer && excluded == null && restorerPays));
        await Restore("receipt-live");
        Check((await store6.ReadState(restorer)).RemoveAds, "A restore whose original payment is still granted keeps remove-ads");
        await Restore("receipt-gone", "receipt-live");
        Check((await store6.ReadState(restorer)).RemoveAds, "Another restore that is still granted keeps remove-ads");
        restorerPays = true;
        await Restore("receipt-gone");
        Check((await store6.ReadState(restorer)).RemoveAds, "The restorer's own remove-ads payment keeps remove-ads");
        restorerPays = false;
        await Restore("receipt-gone", "receipt-void");
        Check(!(await store6.ReadState(restorer)).RemoveAds, "A restore whose original payment was revoked or voided is revoked");

        // ── 소스 선택(런타임 refundSource): 없으면 google, 그 밖의 값은 외부 대조를 끈다.
        Check(RefundSources.Parse(null) == "google" && RefundSources.Parse("google") == "google" && RefundSources.Parse("backnd") == "backnd"
            && RefundSources.Parse("Google") == null && RefundSources.Parse("") == null && RefundSources.Parse(JValue.CreateNull()) == null
            && RefundSources.Parse(1) == null, "refundSource defaults to google and rejects anything else");
        Check(RefundSources.Create("google") is GoogleRefundSource && RefundSources.Create("backnd") is BackndRefundSource && RefundSources.Create(null) == null,
            "Each value builds only its own source");

        // ── 뒤끝 환불 관리 목록: 영수증 검증 때 남긴 상세값으로 호출 계정 결제만 회수하고, 처리를 확인한 미처리 행에 완료를 표시한다.
        static JObject RefundRow(string order, string status, string receipt, string owner, string env = "DEV", bool detailsAsText = true, string refundAt = null)
        {
            var details = new JObject { ["ggdReceipt"] = receipt, ["ggdOwner"] = GoogleReceipt.Hash(owner), ["ggdEnvironment"] = env };
            var row = new JObject { ["orderID"] = order, ["orderStatus"] = status, ["details"] = detailsAsText ? details.ToString() : details };
            if (refundAt != null) row["refundAt"] = refundAt;
            return row;
        }
        var readRows = BackndRefund.ReadRows(new JObject { ["rows"] = new JArray(
            RefundRow("o1", "REFUNDED", "r1", buyer), RefundRow("o2", "REFUND_COMPLETED", "r2", buyer, detailsAsText: false),
            RefundRow("o3", "PURCHASED", "r3", buyer), RefundRow("o4", "BLOCKING_EXCLUDED", "r4", buyer),
            RefundRow("o5", "PURCHASED", "r5", buyer, refundAt: "2026-12-20T00:00:00Z"),
            new JObject { ["orderID"] = "o6", ["orderStatus"] = "REFUNDED", ["details"] = "{broken" },
            new JObject { ["orderID"] = "o7", ["orderStatus"] = "REFUNDED", ["details"] = new JObject() }, "text") });
        Check(readRows.Select(r => r.OrderId).SequenceEqual(new[] { "o1", "o2", "o5" }) && readRows[0].Pending && !readRows[1].Pending && !readRows[2].Pending,
            "Refunded rows with our details are read whatever the user set the status to; only unprocessed rows are pending");
        // 실제 응답처럼 문자열을 JObject.Parse로 읽으면 refundAt은 Date 토큰이 된다.
        var parsedRow = JObject.Parse(new JObject { ["rows"] = new JArray(RefundRow("o8", "PURCHASED", "r8", buyer, refundAt: "2026-12-20T00:00:00Z")) }.ToString());
        Check(parsedRow["rows"][0]["refundAt"].Type == JTokenType.Date && BackndRefund.ReadRows(parsedRow).Single().OrderId == "o8",
            "A refund time parsed as a date still marks the row refunded");

        var store20 = new EconomyChecks.Store();
        var service20 = new EconomyService(store20);
        const string stranger = "someone-else";
        var b1 = Grantable(store20, "b-1", "GPA.b1", 100, false);
        var b2 = Grantable(store20, "b-2", "GPA.b2", 50, false);
        Grantable(store20, "b-3", "GPA.b3", 30, false); // 지급 전 환불
        var b4 = Grantable(store20, "b-4", "GPA.b4", 10, false, stranger);
        Check((string)(await service20.CommitAsync(buyer, new EconomyPlan("g-b1", "google_purchase", "b1", Diamond: 100, Purchase: b1), true))["status"] == "committed"
            && (string)(await service20.CommitAsync(buyer, new EconomyPlan("g-b2", "google_purchase", "b2", Diamond: 50, Purchase: b2)))["status"] == "committed"
            && (string)(await service20.CommitAsync(stranger, new EconomyPlan("g-b4", "google_purchase", "b4", Diamond: 10, Purchase: b4), true))["status"] == "committed", "seed 20");
        JToken rows20 = new JObject { ["rows"] = new JArray(
            RefundRow("GPA.b1", "REFUNDED", "b-1", buyer),
            RefundRow("GPA.b2", "REFUND_COMPLETED", "b-2", buyer),       // 유저가 먼저 완료로 바꿨다: 회수하고 표시는 보내지 않는다
            RefundRow("GPA.b3", "NOTIFICATION_SENT", "b-3", buyer),
            RefundRow("GPA.b4", "REFUNDED", "b-4", buyer),               // 상세값을 호출 계정으로 꾸몄지만 결제는 다른 계정 것
            RefundRow("GPA.b4", "REFUNDED", "b-4", stranger),            // 다른 계정 상세값
            RefundRow("GPA.forged", "REFUNDED", "b-1", buyer),           // 같은 영수증, 다른 주문
            RefundRow("GPA.b1", "REFUNDED", "b-1", buyer, env: "LIVE")) };
        var offsets20 = new List<int>();
        var marks20 = new List<string>();
        var report20 = await BackndRefund.SyncAsync(service20, buyer, "DEV", Access(store20), (_, offset) => { offsets20.Add(offset); return rows20; },
            order => { if (order == "GPA.b1") throw new InvalidOperationException("mark failed"); marks20.Add(order); });
        Check(report20 is { Status: "done", Seen: 7, Revoked: 2, Voided: 1, Missing: 1, Mismatch: 3, Failed: 0 } && offsets20.SequenceEqual(new[] { 0 }),
            "The caller's payments are revoked or voided; other accounts, forged orders and other environments are left alone");
        Check(store20.Purchases["b-1"].PurchaseState == "revoked" && store20.Purchases["b-2"].PurchaseState == "revoked" && store20.Purchases["b-3"].PurchaseState == "voided"
            && store20.Purchases["b-4"].PurchaseState == "granted" && (await store20.ReadState(buyer)).Diamond == 0 && (await store20.ReadState(stranger)).Diamond == 10,
            "Only the caller's wallet is charged");
        Check(marks20.SequenceEqual(new[] { "GPA.b3" }), "Completion is marked only for handled pending rows, and a failed mark does not stop later rows");
        marks20.Clear();
        var again20 = await BackndRefund.SyncAsync(service20, buyer, "DEV", Access(store20), (_, _) => rows20, marks20.Add);
        Check(again20 is { Revoked: 0, Voided: 0 } && marks20.SequenceEqual(new[] { "GPA.b1", "GPA.b3" }) && (await store20.ReadState(buyer)).Diamond == 0,
            "A repeated list never charges twice and retries the failed completion mark");

        // 소스를 바꿔도 같은 원장 키라 한 번만 회수한다(google → backnd, backnd → google).
        var b5 = Grantable(store20, "b-5", "GPA.b5", 20, false);
        var b6 = Grantable(store20, "b-6", "GPA.b6", 20, false);
        Check((string)(await service20.CommitAsync(buyer, new EconomyPlan("g-b5", "google_purchase", "b5", Diamond: 20, Purchase: b5)))["status"] == "committed"
            && (string)(await service20.CommitAsync(buyer, new EconomyPlan("g-b6", "google_purchase", "b6", Diamond: 20, Purchase: b6)))["status"] == "committed", "seed switch");
        bool googleFirst = await IapRefund.RevokeAsync(service20, "DEV", Access(store20), new GooglePlayVoided.Entry("b-5", GoogleReceipt.Hash("GPA.b5"))) == "revoked";
        var switched = await BackndRefund.SyncAsync(service20, buyer, "DEV", Access(store20),
            (_, _) => new JObject { ["rows"] = new JArray(RefundRow("GPA.b5", "REFUNDED", "b-5", buyer), RefundRow("GPA.b6", "REFUNDED", "b-6", buyer)) }, _ => { });
        bool googleAfter = await IapRefund.RevokeAsync(service20, "DEV", Access(store20), new GooglePlayVoided.Entry("b-6", GoogleReceipt.Hash("GPA.b6"))) == "done";
        Check(googleFirst && switched is { Revoked: 1, Seen: 2 } && googleAfter && (await store20.ReadState(buyer)).Diamond == 0
            && store20.Operations.ContainsKey(EconomyService.HashParts(IapRefund.Action, "b-5")) && store20.Operations.ContainsKey(EconomyService.HashParts(IapRefund.Action, "b-6")),
            "Switching sources revokes each payment once under the same ledger key");

        // 목록 실패(PRO 미가입 포함)는 아무것도 하지 않는다. 목록 형식이 다르면 더 넘기지 않는다. 꽉 찬 쪽이면 다음 쪽을 받는다.
        Check((await BackndRefund.SyncAsync(service20, buyer, "DEV", Access(store20), (_, _) => null, _ => throw new InvalidOperationException())).Status == "list_failed",
            "A failed list (no PRO plan) does nothing");
        int calls21 = 0;
        Check((await BackndRefund.SyncAsync(service20, buyer, "DEV", Access(store20), (_, _) => { calls21++; return new JObject(); }, _ => { })) is { Status: "done", Seen: 0 }
            && calls21 == 1, "A response without rows is not paged twenty times");
        var offsets22 = new List<int>();
        var fullPage = new JObject { ["rows"] = new JArray(Enumerable.Range(0, BackndRefund.PageSize).Select(i => RefundRow("p" + i, "PURCHASED", "x" + i, buyer))) };
        await BackndRefund.SyncAsync(service20, buyer, "DEV", Access(store20),
            (_, offset) => { offsets22.Add(offset); return offset == 0 ? fullPage : new JObject { ["rows"] = new JArray() }; }, _ => { });
        Check(offsets22.SequenceEqual(new[] { 0, BackndRefund.PageSize }), "A full page asks for the next one");

        // 마이너스 잔액: 차감은 막고 지급은 받는다.
        Check((string)(await service.CommitAsync(buyer, new EconomyPlan("spend-2", "shop_exchange", "s2", Diamond: -1)))["status"] == "insufficient_balance",
            "Negative balance blocks spending");
        Check((string)(await service.CommitAsync(buyer, new EconomyPlan("gold-spend", "shop_exchange", "g", Gold: 0, Diamond: 0, Essence: 0, Items: null, Stamina: 0)))["status"] == "committed",
            "Unrelated actions still commit while diamonds are negative");
        Check((string)(await service.CommitAsync(buyer, new EconomyPlan("refill", "attendance", "r", Diamond: 50)))["status"] == "committed"
            && (await store.ReadState(buyer)).Diamond == -350, "Grants pay back the debt");

        // 하루 1회 확인 문: 앱 플래그와 무관하게 서버가 계정·KST 05시 날짜마다 한 번 연다.
        var gateStore = new EconomyChecks.Store();
        var gate = new EconomyService(gateStore);
        var before5 = DateTimeOffset.Parse("2026-12-17T19:59:59Z"); // KST 12-18 04:59:59 → 12-17 기간
        var after5 = DateTimeOffset.Parse("2026-12-17T20:00:00Z");  // KST 12-18 05:00:00 → 12-18 기간
        Check(await IapRefund.OpenDailyCheckAsync(gate, "gate-a", before5) == null && gateStore.Operations.Count == 0,
            "No wallet: the gate stays closed and writes nothing, so the first wallet visit that day still checks");
        Check((string)(await gate.CommitAsync("gate-a", new EconomyPlan("open-a", "open", "o"), true))["status"] == "committed", "seed gate-a");
        Check((string)(await gate.CommitAsync("gate-b", new EconomyPlan("open-b", "open", "o"), true))["status"] == "committed", "seed gate-b");
        Check(await IapRefund.OpenDailyCheckAsync(gate, "gate-a", before5) != null, "The first call of the day opens the check");
        Check(await IapRefund.OpenDailyCheckAsync(gate, "gate-a", before5.AddHours(-3)) == null, "A second call in the same 05:00 day does not");
        Check(await IapRefund.OpenDailyCheckAsync(gate, "gate-b", before5) != null, "Accounts have separate gates");
        Check(await IapRefund.OpenDailyCheckAsync(gate, "gate-a", after5) != null, "05:00 KST starts a new day");
        var marker = gateStore.Operations[EconomyService.HashParts(IapRefund.CheckAction, "gate-a", "2026-12-18")];
        Check(marker.Owner == "gate-a" && marker.Action == IapRefund.CheckAction && marker.Outcome == "checked"
            && !string.IsNullOrEmpty(marker.InputHash) && marker.Result == "{}" && !string.IsNullOrEmpty(marker.CommittedAt),
            "The gate row fills every NOT NULL column and is never a committed economy result");
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => IapRefund.OpenDailyCheckAsync(gate, "gate-b", after5)));
        Check(concurrent.Count(state => state != null) == 1, "Concurrent calls open the day's check once");
        var refusing = new EconomyService(new RefusingInserts(gateStore));
        Check(await IapRefund.OpenDailyCheckAsync(refusing, "gate-a", after5.AddDays(1)) == null,
            "If the gate row cannot be written the check is skipped instead of running unguarded");

        var guarded = new[] { "spend_batch", "upgrade_batch", "character_upgrade", "buy_exchange", "buy_daily", "stamina_refill" };
        var unguarded = new[] { "economy_snapshot", "entry_reserve", "battle_settle", "battle_ad_bonus", "attendance_claim", "mail_list", "mail_claim",
            "coupon_list", "coupon_claim", "mission_status", "mission_claim", "round_reward_status", "round_reward_claim", "restore_remove_ads",
            "status", "grant", "qa_status", "qa_grant", null };
        Check(guarded.All(IapRefund.GuardsSpend) && !unguarded.Any(IapRefund.GuardsSpend),
            "Exactly the actions that can spend diamonds check refunds first");
        Console.WriteLine($"PASS {passed} refund checks");
    }

    // 진행 행 하나를 리비전 조건부로 바꾸는 메모리 저장소의 칸.
    internal sealed class SyncRow { internal EconomyOperation Row; }

    // 원장 표시 행 삽입이 늘 실패하는 저장소(키 충돌·DB 거절).
    internal sealed class RefusingInserts(EconomyChecks.Store inner) : IEconomyStore
    {
        public Task<EconomyState> ReadState(string owner) => inner.ReadState(owner);
        public Task<EconomyOperation> ReadOperation(string key) => inner.ReadOperation(key);
        public Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, IapPurchase purchase, bool refund) =>
            inner.TryCommit(current, next, operation, purchase, refund);
        public Task<bool> TryInsertOperation(EconomyOperation operation) => Task.FromResult(false);
        public Task<int> DeleteExpiredOperations(string owner, long cutoffUnix) => inner.DeleteExpiredOperations(owner, cutoffUnix);
    }
}
