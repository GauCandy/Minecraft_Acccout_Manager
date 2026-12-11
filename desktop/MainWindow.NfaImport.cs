using System.Net;

namespace MinecraftSessionTool;

public partial class MainWindow
{
    internal static string[] ReadNfaCodes(string text) => text
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.Ordinal).ToArray();

    private async Task ImportNfaAsync(string text)
    {
        if (busy || importingFiles) return;
        const string operation = "Nhập NFA";
        var codes = ReadNfaCodes(text);
        using var source = new CancellationTokenSource();
        cancellation = source;
        SetBusy(true);
        ReportProgress(operation, 0, codes.Length);
        int completed = 0, invalid = 0, expired = 0, failed = 0;
        bool limited = false;
        var savedIds = new HashSet<string>();
        string? lastId = null;
        try
        {
            foreach (var code in codes)
            {
                if (source.IsCancellationRequested) break;
                if (code.Count(c => c == '.') != 2 ||
                    code.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) ||
                    GameInjector.TokenExpiry(code) is not { } expiry)
                    invalid++;
                else if (expiry <= DateTimeOffset.UtcNow)
                    expired++;
                else
                {
                    try
                    {
                        var session = await MicrosoftAuthService.ValidateMinecraftSessionAsync(code, source.Token);
                        source.Token.ThrowIfCancellationRequested();
                        var saved = CookieStore.Upsert(session.Username, session.FormattedUuid, "", session.AccessToken, "NFA", preserveSource: true);
                        savedIds.Add(saved.Id);
                        lastId = saved.Id;
                    }
                    catch (OperationCanceledException) when (source.IsCancellationRequested) { break; }
                    catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        invalid++;
                    }
                    catch (Exception ex)
                    {
                        limited = ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests };
                        AddLog(ActivityEvent.ProcessingFailed, ActivityLevel.Error, SessionActivityLog.ClassifyFailure(ex));
                        failed++;
                    }
                }
                ReportProgress(operation, ++completed, codes.Length);
                if (limited) break;
            }
        }
        finally
        {
            cancellation = null;
            FinishProgress(operation);
            SetBusy(false);
            if (lastId != null)
            {
                ReloadAccountsList(lastId);
                AddLog(ActivityEvent.NfaImported, ActivityLevel.Success, itemCount: savedIds.Count);
            }
            int unprocessed = codes.Length - completed;
            string summary = $"Đã nhập {savedIds.Count} tài khoản.";
            if (invalid > 0) summary += $" {invalid} mã sai hoặc đã bị thu hồi.";
            if (expired > 0) summary += $" {expired} mã hết hạn.";
            if (failed > 0) summary += $" {failed} mã chưa xác minh được.";
            if (limited) summary += "Minecraft giới hạn lượt thử (HTTP 429).";
            if (unprocessed > 0) summary += $" Còn {unprocessed} mã chưa xử lý.";
            ShowNotice(summary, error: invalid + expired + failed + unprocessed > 0, success: savedIds.Count > 0);
            if (closeAfterCancellation) Close();
        }
    }
}
