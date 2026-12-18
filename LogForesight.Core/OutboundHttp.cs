using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace LogForesight.Core;

/// <summary>
/// 對外連線（PRTG、Sentinel、AI）共用的 HTTP 處理常式設定，三個用戶端各自一份時連線逾時與轉址行為已經分岔：
/// - 連線逾時：連不上的位址在這段時間內失敗，不必等整個請求逾時再乘上重試次數；
/// - 不跟隨轉址：請求帶認證（token、帳密、API key），轉址到別處就是把認證送給對方；
/// - 憑證驗證：呼叫端傳入 <see cref="ServerCertificateTrust"/>（null＝系統預設驗證）；信任判定不採用系統憑證鏈時，
///   建立憑證鏈不下載缺少的中繼憑證——那個結果不會被使用，在封閉網路裡下載卻可能等到逾時，把 TLS 交握拖過連線逾時。
/// </summary>
public static class OutboundHttp
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    public static SocketsHttpHandler CreateHandler(TimeSpan pooledConnectionLifetime,
        ServerCertificateTrust? certificateTrust = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = pooledConnectionLifetime,
            ConnectTimeout = ConnectTimeout,
            AllowAutoRedirect = false
        };
        if (certificateTrust != null)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = certificateTrust.Validate;
            if (!certificateTrust.UsesSystemChain)
                handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true,
                    // 設了憑證鏈原則就以它為準；維持與預設相同的不查撤銷
                    RevocationMode = X509RevocationMode.NoCheck
                };
        }
        return handler;
    }
}
