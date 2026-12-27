using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Amazon.Lambda.Core;
using BackEnd;
using BACKND.Database;
using BACKND.Database.Exceptions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]

namespace BackendFunction;

public class BFunc
{
    private const string PlayerTable = "PlayerData";
    private const int ReceiptVersion = 2;
    // Set only in DEV so database refusal reasons never reach LIVE replies.
    private static BackndEconomyStore devStore;
    private static readonly string BuildId = typeof(BFunc).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(entry => entry.Key == "GgdBuild")?.Value ?? "";

    public Stream Function(Stream stream, ILambdaContext context)
    {
        try
        {
            Backend.Initialize(ref stream);
            devStore = null;
            logEnvironment = null;
            economyLogs.Clear();
            JObject result;
            try { result = RunAsync().GetAwaiter().GetResult(); }
            finally { WriteEconomyLogs(); }
            if ((string)result["status"] == "retry" && devStore?.LastFailure is { } failure) result["dbError"] = failure;
            string status = (string)result["status"];
            if (status is "review_required" or "account_data_conflict")
                LogPurchaseError(context, status);
            return Backend.StringToStream(result.ToString(Formatting.None));
        }
        catch (DatabaseException error)
        {
            context?.Logger?.LogLine("Economy database: " + error.FailureKind);
            return Backend.StringToStream("{\"status\":\"retry\"}");
        }
        catch (Exception)
        {
            // Request data, receipt tokens and signing credentials must stay out of logs and replies.
            context?.Logger?.LogLine("Google IAP: unhandled_failure");
            return Backend.StringToStream("{\"status\":\"retry\"}");
        }
    }

    private static void LogPurchaseError(ILambdaContext context, string status)
    {
        context?.Logger?.LogLine("Google IAP: " + status);
        try
        {
            var log = new Param();
            log.Add("status", status);
            Backend.GameLog.InsertLogV2("GooglePurchaseError", log);
        }
        catch (Exception)
        {
            // Log delivery does not change the purchase outcome.
        }
    }

    private static readonly List<JObject> economyLogs = new();
    // DEV·LIVE 펑션이 한 뒤끝 프로젝트의 게임 로그를 함께 쓰므로 거래 로그에 환경을 적는다(LIVE 조사에 DEV 호출이 섞이지 않게).
    private static string logEnvironment;

    // 응답 전에 끝낸다. 뒤에 남기면 다음 호출의 다른 유저 인증으로 기록될 수 있다.
    private static void WriteEconomyLogs()
    {
        if (economyLogs.Count == 0) return;
        try
        {
            var (actions, count, transactions) = EconomyLog.Combine(economyLogs);
            var log = new Param();
            log.Add("actions", actions);
            log.Add("count", count);
            log.Add("transactions", transactions);
            if (logEnvironment != null) log.Add("environment", logEnvironment);
            Backend.GameLog.InsertLogV2(EconomyLog.LogType, log, EconomyLog.RetentionDays);
        }
        catch (Exception) { } // 원장이 근거다. 로그가 빠져도 지급 결과는 그대로 둔다.
    }

    internal static string ReadAuthenticatedOwner(LitJson.JsonData userInfo)
    {
        if (userInfo is not { IsObject: true } || !userInfo.ContainsKey("row")) return null;
        var row = userInfo["row"];
        if (row is not { IsObject: true } || !row.ContainsKey("inDate")) return null;
        var inDate = row["inDate"];
        if (inDate is not { IsString: true }) return null;
        string owner = (string)inDate;
        return string.IsNullOrWhiteSpace(owner) ? null : owner;
    }

    private static async Task<JObject> RunAsync()
    {
        var requestTime = DateTimeOffset.UtcNow;
        using var runtimeStream = typeof(BFunc).Assembly.GetManifestResourceStream("PurchaseRuntime.json");
        if (runtimeStream == null) return Status("not_configured");
        using var runtimeReader = new StreamReader(runtimeStream);
        using var runtimeJson = new JsonTextReader(runtimeReader) { DateParseHandling = DateParseHandling.None };
        var runtime = JObject.Load(runtimeJson);
        string environment = (string)runtime["environment"];
        if (!Guid.TryParse((string)runtime["databaseId"], out Guid database) || (environment != "DEV" && environment != "LIVE"))
            return Status("not_configured");
        // 전환일 C(원장 보존 2단계): 이 시각부터 구형 앱(economyVersion 1)을 받지 않고, v1 요청 ID는 30일 뒤 기한이 끝난다.
        // 없으면 둘 다 열어 둔다. 잘못 쓴 값은 조용히 무시하지 않고 펑션 전체를 not_configured로 막는다(배포 확인에서 드러난다).
        DateTimeOffset? v1Until = null;
        if (runtime["economyV1Until"] != null)
        {
            if (!RequestId.TryParseSwitch((string)runtime["economyV1Until"], out var until))
                return Status("not_configured");
            v1Until = until;
        }

        var user = Backend.BMember.GetUserInfoV2();
        if (!user.IsSuccess()) return Status("account_required");
        string owner = ReadAuthenticatedOwner(user.GetReturnValuetoJSON());
        if (owner == null) return Status("account_required");

        // 모든 인증 계정을 받는다(2026-12-03 결정). owner는 호출자 인증에서만 정해져 다른 계정 지갑에 접근할 수 없다.

        var request = JObject.Parse(Backend.Content.ToJson());
        var db = new Client(database.ToString());
        var store = new BackndEconomyStore(db);
        if (environment == "DEV") devStore = store;
        logEnvironment = environment;
        var economy = new EconomyService(store, economyLogs.Add, () => requestTime, v1Until?.AddDays(RequestId.ValidDays));
        string operation = (string)request["operation"];
        if (operation == "qa_cas_probe")
            return environment == "DEV" ? await store.ProbeStaleRevisionAsync(owner) : Status("live_disabled");
        if (operation is "economy_snapshot" or "buy_exchange" or "buy_daily" or Attendance.Claim
            or AdminMail.ListAction or AdminMail.Action or CouponClaim.ListAction or CouponClaim.Action
            or ResearchUpgrade.Action or BattleRun.Entry or BattleRun.Settle or BattleRun.AdBonus or BattleRun.Refill or SpendBatch.Action or CharacterUpgrade.Action
            or RoundReward.Claim or RoundReward.StatusAction or MissionClaim.Action or MissionClaim.StatusAction)
        {
            if (!RequestId.AcceptsClient((int?)request["economyVersion"], requestTime, v1Until)) return Status("client_update_required");
            // 스냅샷을 부르지 않는 클라이언트도 환불 뒤 다이아를 계속 쓰지 못하게, 다이아를 차감할 수 있는 행동 앞에서 하루 1회 확인한다.
            if (IapRefund.GuardsSpend(operation)) await DailyRefundCheckAsync(db, economy, owner, environment, requestTime);
            if (operation is AdminMail.ListAction or AdminMail.Action or CouponClaim.ListAction or CouponClaim.Action
                && !string.Equals(DbTables.Prefix, environment + "_", StringComparison.OrdinalIgnoreCase))
                return Status("not_configured");
            if (operation == AdminMail.ListAction)
                return await AdminMail.ListAsync(db, economy, owner, MailRewards.Enabled(runtime, AdminMail.EnabledKey),
                    environment, requestTime, ResearchUpgrade.ReadChart);
            if (operation == AdminMail.Action)
                return await AdminMail.ClaimAsync(economy, owner, request, MailRewards.Enabled(runtime, AdminMail.EnabledKey),
                    environment, requestTime, ResearchUpgrade.ReadChart,
                    id => db.From<AdminMailPost>().Where(row => row.PostId == id && row.Owner == owner).FirstOrDefault());
            if (operation == CouponClaim.ListAction)
                return await CouponClaim.ListAsync(economy, owner, MailRewards.Enabled(runtime, CouponClaim.EnabledKey),
                    environment, runtime[CouponClaim.CampaignsKey], requestTime, ResearchUpgrade.ReadChart, new BackndCouponInbox());
            if (operation == CouponClaim.Action)
                return await CouponClaim.ClaimAsync(economy, owner, request, MailRewards.Enabled(runtime, CouponClaim.EnabledKey),
                    environment, runtime[CouponClaim.CampaignsKey], requestTime, ResearchUpgrade.ReadChart, new BackndCouponInbox());
            if (operation == Attendance.Claim)
                return await Attendance.ClaimAsync(economy, owner, request, requestTime,
                    Attendance.ParseRewards(runtime["attendanceRewards"]));
            if (operation == ResearchUpgrade.Action) return await ResearchUpgrade.ApplyAsync(economy, owner, request, environment);
            if (operation == CharacterUpgrade.Action)
                return await CharacterUpgrade.ApplyAsync(economy, owner, request, environment, ResearchUpgrade.ReadChart);
            if (operation == SpendBatch.Action)
                return await SpendBatch.ApplyAsync(economy, owner, request, environment, requestTime, ResearchUpgrade.ReadChart,
                    attendanceRewards: Attendance.ParseRewards(runtime["attendanceRewards"]), runtime: runtime);
            if (operation == BattleRun.Entry)
                return await BattleRun.ReserveAsync(economy, owner, request, environment, requestTime, ResearchUpgrade.ReadChart);
            if (operation == BattleRun.Settle)
                return await BattleRun.SettleAsync(economy, owner, request, environment, runtime, ResearchUpgrade.ReadChart, requestTime);
            if (operation == BattleRun.AdBonus) return await BattleRun.ClaimAdBonusAsync(economy, owner, request);
            if (operation == RoundReward.Claim)
                return await RoundReward.ClaimAsync(economy, owner, request, environment, runtime, ResearchUpgrade.ReadChart);
            if (operation == MissionClaim.Action)
                return await MissionClaim.ClaimAsync(economy, owner, request, requestTime, runtime, environment, ResearchUpgrade.ReadChart);
            if (operation == MissionClaim.StatusAction)
                return await MissionClaim.StatusAsync(economy, owner, requestTime, runtime, environment, ResearchUpgrade.ReadChart);
            if (operation == RoundReward.StatusAction)
                return await RoundReward.StatusAsync(economy, owner, environment, runtime, ResearchUpgrade.ReadChart);
            if (operation == BattleRun.Refill)
                return await BattleRun.RefillAsync(economy, owner, request, environment, requestTime, ResearchUpgrade.ReadChart);
            if (operation != "economy_snapshot") return await ShopExchange.BuyAsync(economy, owner, request, operation == "buy_daily", environment);
            // 기존 유저가 모두 테스트 계정이라 LIVE도 첫 스냅샷에서 빈 지갑을 연다(2026-12-04 결정).
            var snapshot = await EconomyAccountOpening.SnapshotAsync(economy, owner, allowAutoOpen: true);
            // 환불 회수 확인: 서버가 계정·날짜마다 1회 연다(2026-12-17). 앱의 refundCheck 값은 쓰지 않는다(건너뛰기·연타 방지).
            // 호출 수를 늘리지 않게 스냅샷에 얹는다(요금 규칙 R2). 확인했으면 회수 여부와 관계없이 스냅샷을 다시 읽는다.
            if ((string)snapshot["status"] == "ready" && await DailyRefundCheckAsync(db, economy, owner, environment, requestTime))
                snapshot = await EconomyAccountOpening.SnapshotAsync(economy, owner, allowAutoOpen: false);
            // 서버 경제 이전 패키지 구매를 계정당 한 번 서버 한도로 옮긴다. 옮긴 뒤에는 추가 조회가 없다.
            snapshot = await LegacyPackages.ImportAsync(economy, owner, snapshot, requestTime, ReadPurchaseHistory,
                async receiptId => await FindPurchase(db, receiptId) != null);
            if ((string)snapshot["status"] == "ready")
            {
                snapshot["spendBatchVersion"] = 1;
                snapshot["spendBatchAttendance"] = 1; // 출석 수령도 spend_batch 항목으로 받는다(2026-12-08).
                snapshot["spendBatchActions"] = new JArray(SpendBatch.Actions); // 목록에 없는 행동은 앱이 단건으로 보낸다(2026-12-20).
                snapshot["upgradeBatchCharacters"] = 1; // 캐릭터 강화도 upgrade_batch 단계로 받는다(2026-12-14).
                // 이관이 끝나지 않은 계정은 한도가 비어 보이므로 앱이 패키지 결제를 시작하지 않는다.
                if (!LegacyPackages.IsDone(snapshot["snapshot"]?["packageCounts"] as JObject)) snapshot["packageImportPending"] = 1;
            }
            snapshot = await Attendance.RecordVisitAsync(economy, owner, snapshot, requestTime,
                Attendance.ParseRewards(runtime["attendanceRewards"]));
            return await MissionClaim.RecordVisitAsync(economy, owner, snapshot, requestTime,
                (string)snapshot["status"] == "ready" ? MissionClaim.Load(runtime, environment, ResearchUpgrade.ReadChart) : null);
        }
        if ((int?)request["receiptVersion"] != ReceiptVersion) return Status("client_update_required");
        string publicKey = (string)runtime["googlePlayPublicKey"];
        if (string.IsNullOrWhiteSpace(publicKey)) return Status("not_configured");
        using var rsa = GoogleReceipt.ImportPublicKey(publicKey);
        if (operation == RestoreRemoveAdsAction)
            return TryReadCutover(runtime, out var restoreCutover)
                ? await RestoreRemoveAdsAsync(db, economy, owner, environment, rsa, (string)request["receipt"], restoreCutover)
                : Status("not_configured");
        // qa_*는 DEV 검사용으로 주문을 확정하지 않는다. 일반 grant는 지급 후 클라이언트가 Play 주문을 확정한다.
        bool qa = operation is "qa_status" or "qa_grant";
        if (!qa && operation is not ("status" or "grant")) return Status("invalid_request");
        if (qa && environment != "DEV") return Status("live_disabled");
        if (!TryReadCutover(runtime, out var qaCutover)) return Status("not_configured");
        // build: 배포 도구가 업로드한 소스가 실제로 반영됐는지 비교하는 식별값(functions.mjs sourceBuildId).
        if (operation == "status") return new JObject { ["status"] = "ready", ["receiptVersion"] = ReceiptVersion, ["build"] = BuildId };
        if (operation == "qa_status")
        {
            await FindPurchase(db, "schema-probe");
            await economy.ReadStateAsync(owner);
            await economy.ReadOperationAsync("schema-probe");
            return new JObject { ["status"] = "qa_ready", ["receiptVersion"] = ReceiptVersion };
        }

        string rawReceipt = (string)request["receipt"];
        var receipt = GoogleReceipt.Read(rawReceipt, owner, rsa, out string receiptReject);
        // DEV만 거절한 검사 이름을 붙인다(클라이언트는 granted만 성공으로 본다).
        if (receipt == null) return Status(environment == "DEV" ? "invalid_purchase:" + receiptReject : "invalid_purchase");
        string productId = (string)request["productId"];
        if (productId != receipt.ProductId) return Status(environment == "DEV" ? "invalid_purchase:product_id" : "invalid_purchase");
        string receiptId = receipt.Id;

        var purchase = await FindPurchase(db, receiptId);
        if (purchase != null)
        {
            if (!purchase.Matches(receipt, owner)) return Status("review_required");
            if (purchase.PurchaseState == "granted")
                return await ReplayGrantedAsync(economy, purchase, owner, environment, receiptId, productId, qa);
            if (purchase.PurchaseState is "revoked" or "review_required" || purchase.PurchaseState is not ("reserved" or "verified"))
                return Status("review_required");
        }
        else
        {
            if (receipt.Acknowledged || receipt.PurchaseTimeMs < qaCutover.ToUnixTimeMilliseconds()) return Status("review_required");
            if (await economy.ReadStateAsync(owner) == null) return Status("account_not_ready");
            var row = ReadPlayer(out string readFailure);
            if (row == null) return Status(readFailure);
            string previousGrant = CheckGrant(ReadArray(row, "DiamondPurchases"), receiptId, productId);
            if (previousGrant != null) return Status("review_required");

            var payout = FindPayout(receipt.ProductId);
            if (payout == null) return Status("unknown_product");
            string reservedPeriod = null;
            if (productId.StartsWith("package_", StringComparison.Ordinal))
            {
                var (packageStatus, offer) = ShopExchange.FindPackageOffer(environment, productId, payout);
                if (packageStatus != null) return Status(packageStatus);
                reservedPeriod = offer.PeriodKey(DateTimeOffset.FromUnixTimeMilliseconds(receipt.PurchaseTimeMs));
            }
            purchase = await ReservePurchase(db, receipt, owner, payout, reservedPeriod);
            if (purchase == null) return Status("retry");
            if (!purchase.Matches(receipt, owner)) return Status("review_required");
            if (purchase.PurchaseState == "granted")
                return await ReplayGrantedAsync(economy, purchase, owner, environment, receiptId, productId, qa);
            if (purchase.PurchaseState is not ("reserved" or "verified")) return Status("review_required");
        }

        if (purchase.PurchaseState == "reserved")
        {
            var param = new ReceiptParam("google", rawReceipt)
                .AddDetail("ggdVerification", purchase.VerificationNonce)
                .AddDetail("ggdReceipt", receiptId)
                .AddDetail("ggdOrder", purchase.OrderHash)
                .AddDetail("ggdOwner", GoogleReceipt.Hash(purchase.Owner))
                .AddDetail("ggdEnvironment", environment)
                .AddDetailItemId(purchase.ProductId);
            var validated = Backend.Receipt.ValidateReceipt(param);
            string errorCode = validated.GetErrorCode();
            JObject body = validated.IsSuccess() || errorCode is "UsedReceipt" or "BadParameterException"
                ? JObject.Parse(validated.GetReturnValuetoJSON().ToJson()) : null;
            var (status, verifiedAt) = EvaluateVerification(purchase, environment, validated.IsSuccess(), errorCode, body);
            if (status != null) return Status(status);

            var saved = await db.From<IapPurchase>()
                .Where(x => x.ReceiptId == receiptId && x.PurchaseState == "reserved")
                .Set(x => x.PurchaseState, "verified")
                .Set(x => x.VerifiedAt, verifiedAt)
                .Update();
            if (saved.AffectedRows != 1)
            {
                purchase = await FindPurchase(db, receiptId);
                if (purchase == null) return Status("retry");
                if (!purchase.Matches(receipt, owner)) return Status("review_required");
                if (purchase.PurchaseState == "granted")
                    return await ReplayGrantedAsync(economy, purchase, owner, environment, receiptId, productId, qa);
                if (purchase.PurchaseState != "verified") return Status("review_required");
            }
            else
            {
                purchase.PurchaseState = "verified";
                purchase.VerifiedAt = verifiedAt;
            }
        }

        if (!IapPurchase.TryParseGrantPayload(purchase.GrantPayload, out int diamond, out int gold, out int essence, out bool removeAds))
            return Status("review_required");

        string period = null;
        PackagePurchaseLimit packageLimit = null;
        if (productId.StartsWith("package_", StringComparison.Ordinal))
        {
            var payout = new Payout(diamond, gold, essence);
            var (packageStatus, offer) = ShopExchange.FindPackageOffer(environment, productId, payout);
            if (packageStatus != null) return Status(packageStatus);
            period = string.IsNullOrEmpty(purchase.PackagePeriod)
                ? offer.PeriodKey(DateTimeOffset.FromUnixTimeMilliseconds(receipt.PurchaseTimeMs))
                : purchase.PackagePeriod;
            purchase.PackagePeriod = period;
            if (!await LegacyPackages.EnsureAsync(economy, owner, requestTime, ReadPurchaseHistory,
                async id => await FindPurchase(db, id) != null))
            {
                LogPurchaseError(null, "legacy_package_pending");
                return Status("retry");
            }
            packageLimit = new PackagePurchaseLimit(ShopExchange.PackageCountKey(productId, period), offer.Limit, () => requestTime);
        }
        else
        {
            purchase.PackagePeriod = null;
        }

        var plan = new EconomyPlan(purchase.OperationKey, "google_purchase", PurchaseInput(environment, purchase),
            diamond, gold, essence, removeAds, Purchase: purchase, PackageLimit: packageLimit);
        var committed = await economy.CommitAsync(owner, plan);
        return FormatGrant(committed, receiptId, productId, qa);
    }

    // 서버 지급 시작 시각. 이보다 앞선 결제는 서버 지급 기록이 없다.
    private static bool TryReadCutover(JObject runtime, out DateTimeOffset cutover) =>
        DateTimeOffset.TryParseExact((string)runtime["qaPurchasesFromUtc"], "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out cutover);

    internal const string RestoreRemoveAdsAction = "restore_remove_ads";
    private const string RestoreRemoveAdsOperation = RemoveAdsRestore.Operation;

    // 광고 제거는 Play 계정 보유 상품이라 같은 Play 계정 영수증이면 지금 게임 계정에도 연다(구매 복구). 계정·영수증마다 1회, 환불된 영수증은 거절.
    // 구매 계정이 아니면 영수증당 RemoveAdsRestore.AccountLimit 계정까지만 연다(유포된 영수증 차단, 2026-12-17).
    private static async Task<JObject> RestoreRemoveAdsAsync(Client db, EconomyService economy, string owner, string environment, RSA rsa, string rawReceipt,
        DateTimeOffset cutover)
    {
        var receipt = GoogleReceipt.Read(rawReceipt, owner, rsa, out string reject, requireOwner: false);
        if (receipt == null || receipt.ProductId != "remove_ads")
            return Status(environment == "DEV" ? "invalid_purchase:" + (reject ?? "product_id") : "invalid_purchase");
        var purchase = await FindPurchase(db, receipt.Id);
        if (purchase != null && purchase.PurchaseState is "revoked" or "voided") return Status("refunded");
        if (!RemoveAdsRestore.IsPaid(purchase, receipt, cutover)) return Status("review_required");
        var state = await economy.ReadStateAsync(owner);
        if (state == null) return Status("account_not_ready");
        if (state.RemoveAds) return new JObject { ["status"] = "restored", ["snapshot"] = state.Snapshot() };
        bool buyer = receipt.AccountHash == GoogleReceipt.Hash(owner) || purchase?.Owner == owner;
        string slot = await RemoveAdsRestore.ClaimSlotAsync(economy, owner, receipt.Id, buyer);
        if (slot != null) return Status(slot);
        var plan = new EconomyPlan(RemoveAdsRestore.RestoreKey(owner, receipt.Id), RestoreRemoveAdsOperation,
            EconomyService.HashParts(environment, receipt.Id), UnlockRemoveAds: true, RetryableRejection: true,
            Result: new JObject { ["receiptId"] = receipt.Id }.ToString(Formatting.None));
        var result = await economy.CommitAsync(owner, plan);
        // 이미 복구한 영수증이 환불로 회수됐으면 재생 결과에 광고 제거가 없다.
        if ((string)result["status"] == "committed")
            result["status"] = (bool?)result["snapshot"]?["removeAds"] == true ? "restored" : "refunded";
        return result;
    }

    private static async Task<JObject> ReplayGrantedAsync(EconomyService economy, IapPurchase purchase, string owner,
        string environment, string receiptId, string productId, bool qa)
    {
        var storedOperation = await economy.ReadOperationAsync(purchase.OperationKey);
        if (storedOperation == null) return Status("review_required");
        var replay = await economy.ReplayAsync(storedOperation, owner, "google_purchase", PurchaseInput(environment, purchase));
        return FormatGrant(replay, receiptId, productId, qa);
    }

    private static JObject ReadPlayer(out string failure)
    {
        var response = Backend.GameData.GetMyData(PlayerTable, new Where());
        failure = "retry";
        if (!response.IsSuccess()) return null;
        var rows = JArray.Parse(response.FlattenRows().ToJson());
        failure = "account_not_ready";
        return rows.Count == 1 ? rows[0] as JObject : null;
    }

    // 열이 없거나 비었으면 "", 조회 실패나 행이 하나가 아니면 null. 이관 실패로 스냅샷을 막지 않는다.
    private static string ReadPurchaseHistory()
    {
        try { return ReadPlayer(out _) is { } row ? (string)row["DiamondPurchases"] ?? "" : null; }
        catch (Exception) { LogPurchaseError(null, "legacy_package_read_failed"); return null; }
    }

    internal static string CheckGrant(JArray ledger, string receiptId, string productId)
    {
        var matches = ledger.OfType<JObject>().Where(entry => (string)entry["Id"] == receiptId).ToArray();
        if (matches.Length == 0) return null;
        return matches.Length == 1 && (string)matches[0]["ProductId"] == productId ? "granted" : "account_data_conflict";
    }

    // 하루 1회 환불 확인. 문을 연 호출만 확인하고 true. 문·확인의 실패는 본 행동을 막지 않는다(그날은 건너뛰고 다음 날 다시 확인).
    private static async Task<bool> DailyRefundCheckAsync(Client db, EconomyService economy, string owner, string environment, DateTimeOffset now)
    {
        try
        {
            var state = await IapRefund.OpenDailyCheckAsync(economy, owner, now);
            if (state == null) return false;
            // 계정들의 그날 첫 요청이 환경 전체의 Google 환불 대조를 이어 간다(완료되면 다음 날까지 조회 1회로 끝난다).
            var started = DateTimeOffset.UtcNow;
            await SyncGoogleRefundsAsync(db, environment);
            await SyncRefundsAsync(db, economy, owner, environment, state.RemoveAds);
            // 대조와 정리를 합쳐 4초 안에 끝낸다(펑션 1회 10초 제한). 남은 시간이 짧으면 정리는 다음 날로 미룬다.
            int cleanupMs = 4000 - (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
            int cleaned = cleanupMs < 500 ? -2 : await economy.DeleteExpiredOperationsAsync(owner, now, Math.Min(3000, cleanupMs));
            // Lambda 로그만 남긴다. 원격 게임 로그는 동기 호출이라 정리 상한을 다시 늘린다.
            if (cleaned < 0) Console.WriteLine("Economy cleanup: " + (cleaned == -2 ? "timeout" : "failed"));
            return true;
        }
        catch (Exception) { LogPurchaseError(null, "refund_gate_failed"); return false; }
    }

    private static bool refundKeyMissingLogged;

    // Google 무효 구매 목록으로 이 환경의 환불을 회수한다(2026-12-26, 뒤끝 환불 관리 PRO 대신). 실패는 본 요청을 막지 않는다.
    private static async Task SyncGoogleRefundsAsync(Client db, string environment)
    {
        try
        {
            var key = GooglePlayVoided.Key;
            if (key == null)
            {
                if (!refundKeyMissingLogged) Console.WriteLine("Refund sync: no service account key");
                refundKeyMissingLogged = true;
                return;
            }
            // 다른 환경 테이블의 결제를 회수하지 않는다.
            if (!string.Equals(DbTables.Prefix, environment + "_", StringComparison.OrdinalIgnoreCase)) return;
            // 다른 계정의 회수가 호출 계정의 경제 로그·DEV 실패 사유에 섞이지 않게 별도 저장소로 커밋한다.
            var store = new BackndEconomyStore(db);
            string syncKey = IapRefund.SyncKey(environment);
            var report = await IapRefund.SyncAsync(new EconomyService(store), environment,
                new IapRefund.PurchaseAccess(receiptId => FindPurchase(db, receiptId),
                    (owner, excluded) => OtherRemoveAdsAsync(db, owner, excluded), purchase => VoidUngrantedAsync(db, purchase)),
                new IapRefund.SyncStorage(
                    () => store.ReadOperation(syncKey),
                    async row =>
                    {
                        try { return await store.TryInsertOperation(row); }
                        catch (DatabaseException) { return false; }
                    },
                    store.TryUpdateRefundSync),
                async (start, end, page) =>
                {
                    using var timeout = new System.Threading.CancellationTokenSource(IapRefund.FetchTimeout);
                    return await GooglePlayVoided.ListAsync(key, start, end, page, timeout.Token);
                },
                () => DateTimeOffset.UtcNow);
            // 건수와 검토할 영수증 ID(해시)만 남긴다(토큰·주문 번호 없음).
            if (report.Status is not ("done_today" or "waiting" or "busy")) Console.WriteLine("Refund sync: " + environment + " " + report);
        }
        // Lambda 로그만 남긴다. 원격 게임 로그는 동기 호출이고 호출 계정 이름으로 남는다.
        catch (Exception error) { Console.WriteLine("Refund sync: " + environment + " failed " + error.GetType().Name); }
    }

    // 다른 게임 계정에서 복구한 광고 제거의 원구매가 환불되면 회수한다. 광고 제거가 있는 계정만 복구 기록을 읽는다(질의 1회).
    // 실패는 스냅샷을 막지 않는다. 다음 확인 때 다시 확인한다.
    private static async Task SyncRefundsAsync(Client db, EconomyService economy, string owner, string environment, bool removeAds)
    {
        if (!removeAds) return;
        try
        {
            var operations = await db.From<EconomyOperation>()
                .Where(x => x.Owner == owner && x.Action == RestoreRemoveAdsOperation && x.Outcome == "committed").Take(100).ToList();
            var restored = operations.Select(x => RestoredReceipt(x.Result)).Where(id => !string.IsNullOrEmpty(id)).ToArray();
            if (restored.Length == 0) return;
            await IapRefund.RevokeRestoredAsync(economy, owner, environment, restored, receiptId => FindPurchase(db, receiptId),
                (who, excluded) => OtherRemoveAdsAsync(db, who, excluded));
        }
        catch (Exception) { LogPurchaseError(null, "restore_refund_failed"); }
    }

    // 같은 계정의 다른 지급 결제가 광고 제거를 주는지. 지급 이력 전체를 넘겨 본다.
    private static async Task<bool> OtherRemoveAdsAsync(Client db, string owner, string excludedReceipt)
    {
        for (int offset = 0; ; offset += 100)
        {
            var page = await db.From<IapPurchase>().Where(x => x.Owner == owner && x.PurchaseState == "granted")
                .OrderBy(x => x.ReceiptId).Skip(offset).Take(100).ToList();
            if (page.Any(x => x.ReceiptId != excludedReceipt && IapPurchase.TryParseGrantPayload(x.GrantPayload, out _, out _, out _, out bool ads) && ads))
                return true;
            if (page.Count < 100) return false;
        }
    }

    // 지급 전 환불: 재화 변화 없이 voided로 막는다(지급 경로는 reserved·verified만 받는다).
    private static async Task<bool> VoidUngrantedAsync(Client db, IapPurchase purchase)
    {
        string at = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        string receiptId = purchase.ReceiptId, owner = purchase.Owner, state = purchase.PurchaseState;
        var saved = await db.From<IapPurchase>().Where(x => x.ReceiptId == receiptId && x.Owner == owner && x.PurchaseState == state)
            .Set(x => x.PurchaseState, "voided").Set(x => x.StoreState, "refunded").Set(x => x.RevokedAt, at).Update();
        return saved.AffectedRows == 1;
    }

    private static string RestoredReceipt(string result)
    {
        try { return (string)JObject.Parse(string.IsNullOrEmpty(result) ? "{}" : result)["receiptId"]; }
        catch (JsonException) { return null; }
    }

    private static Task<IapPurchase> FindPurchase(Client db, string receiptId) =>
        db.From<IapPurchase>().Where(x => x.ReceiptId == receiptId).FirstOrDefault();

    private static string PurchaseInput(IapPurchase purchase, string environment) =>
        EconomyService.HashParts(environment, purchase.ProductId, purchase.ReceiptId, purchase.OrderHash);

    private static string PurchaseInput(string environment, IapPurchase purchase) =>
        PurchaseInput(purchase, environment);

    private static JObject FormatGrant(JObject result, string receiptId, string productId, bool qa)
    {
        if ((string)result["status"] != "committed") return result;
        result["status"] = qa ? "qa_granted" : "granted";
        result["receiptId"] = receiptId;
        result["productId"] = productId;
        result["confirm"] = !qa;
        return result;
    }

    private static async Task<IapPurchase> ReservePurchase(Client db, GoogleReceipt receipt,
        string owner, Payout payout, string packagePeriod)
    {
        var reservation = new IapPurchase
        {
            ReceiptId = receipt.Id,
            Owner = owner,
            ProductId = receipt.ProductId,
            OrderHash = receipt.OrderHash,
            VerificationNonce = Guid.NewGuid().ToString("N"),
            PurchaseState = "reserved",
            StoreState = "pending",
            GrantPayload = IapPurchase.SerializeGrantPayload(payout.Diamond, payout.Gold, payout.Essence, receipt.ProductId == "remove_ads"),
            PackagePeriod = string.IsNullOrEmpty(packagePeriod) ? null : packagePeriod,
            VerifiedAt = null,
            GrantedAt = null,
            RevokedAt = null
        };
        try
        {
            var inserted = await db.From<IapPurchase>().Insert(reservation);
            if (inserted.AffectedRows == 1) return reservation;
        }
        catch (DatabaseException)
        {
            // A concurrent insert or an ambiguous response can leave the winning reservation in the database.
            var existing = await FindPurchase(db, receipt.Id);
            if (existing == null) throw;
            return existing;
        }
        return await FindPurchase(db, receipt.Id);
    }

    internal static (string Status, string VerifiedAt) EvaluateVerification(IapPurchase purchase, string environment,
        bool success, string errorCode, JObject body)
    {
        if (success)
        {
            string usedDate = (string)body?["usedDate"];
            return IsVerificationDate(usedDate) ? (null, usedDate) : ("retry", null);
        }
        if (errorCode == "UsedReceipt")
        {
            var info = body?["errorData"]?["receiptInfo"] as JObject;
            string usedDate = (string)info?["inDate"];
            if (!IsVerificationDate(usedDate) || info["details"]?.Type != JTokenType.String
                || string.IsNullOrEmpty(purchase.VerificationNonce))
                return ("review_required", null);
            JObject details;
            try { details = JObject.Parse((string)info["details"]); }
            catch (JsonException) { return ("review_required", null); }

            // Details can be supplied by other BACKND callers. The server-only nonce ties them to our reservation.
            bool matches = (string)details["ggdVerification"] == purchase.VerificationNonce
                && (string)details["ggdReceipt"] == purchase.ReceiptId
                && (string)details["ggdOrder"] == purchase.OrderHash
                && (string)details["ggdOwner"] == GoogleReceipt.Hash(purchase.Owner)
                && (string)details["ggdEnvironment"] == environment
                && (string)details["itemId"] == purchase.ProductId;
            return matches ? (null, usedDate) : ("review_required", null);
        }
        if (errorCode == "AbnormalReceipt") return ("invalid_purchase", null);
        return (string)body?["errorData"]?["errorType"] switch
        {
            "INVALID_TOKEN" => ("invalid_purchase", null),
            "PERMISSION_DENIED" => ("play_permission_denied", null),
            _ => ("retry", null)
        };
    }

    private static bool IsVerificationDate(string date) =>
        DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _);

    private static JArray ReadArray(JObject row, string key) => JArray.Parse((string)row[key] ?? "[]");
    private static JObject Status(string status) => new() { ["status"] = status };

    internal sealed record Payout(int Diamond, int Gold, int Essence);

    internal static Payout FindPayout(string id)
    {
        using var source = typeof(BFunc).Assembly.GetManifestResourceStream("IapCatalog.json");
        using var reader = new StreamReader(source);
        var product = JObject.Parse(reader.ReadToEnd())["products"].OfType<JObject>().SingleOrDefault(p => (string)p["id"] == id);
        if (product == null) return null;

        // The catalog currently has no store-specific aliases. Reject an unsupported catalog rather than guess.
        if (product["storeIDs"] is not JArray storeIds || storeIds.Count != 0 ||
            product["payouts"] is not JArray payouts) return null;
        var amounts = new Dictionary<string, int>();
        foreach (var row in payouts.OfType<JObject>())
        {
            string kind = (string)row["st"];
            decimal amount = (decimal?)row["q"] ?? 0;
            if ((string)row["t"] != "Currency" || kind is not ("Diamond" or "Gold" or "Essence")
                || amount <= 0 || amount > int.MaxValue || decimal.Truncate(amount) != amount
                || !amounts.TryAdd(kind, (int)amount)) return null;
        }
        int diamonds = amounts.GetValueOrDefault("Diamond");
        bool removeAds = id == "remove_ads";
        if (removeAds ? payouts.Count != 0 || (int?)product["type"] != 1 : diamonds <= 0 || (int?)product["type"] != 0) return null;
        return new Payout(diamonds, amounts.GetValueOrDefault("Gold"), amounts.GetValueOrDefault("Essence"));
    }
}
