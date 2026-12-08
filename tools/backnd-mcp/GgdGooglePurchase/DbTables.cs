namespace BackendFunction;

// 뒤끝 DB는 프로젝트당 하나라 환경을 테이블 접두어로 나눈다. GGD_PURCHASE_ENVIRONMENT=LIVE 빌드만 live_, 그 외(DEV·로컬·테스트)는 dev_.
internal static class DbTables
{
#if GGD_LIVE
    public const string Prefix = "live_";
#else
    public const string Prefix = "dev_";
#endif
    public const string EconomyState = Prefix + "economystate";
    public const string EconomyOperation = Prefix + "economyoperation";
    public const string IapPurchase = Prefix + "iap_purchase";
    public const string AdminMail = Prefix + "adminmail";
}
