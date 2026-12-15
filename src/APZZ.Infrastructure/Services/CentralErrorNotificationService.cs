using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using APZZ.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace APZZ.Infrastructure.Services;

/// <summary>
/// Centralized exception handler that redacts sensitive secrets from logs and
/// rate-limits/deduplicates identical error popups to prevent infinite dialog storms.
/// </summary>
public sealed class CentralErrorNotificationService : ICentralErrorHandler
{
    private static readonly Regex SensitivePairRegex = new(
        @"(?i)(password|pwd|secret|token|signature|private\s*key|salt)\s*[=:]\s*([^\s,;""'}]+)",
        RegexOptions.Compiled);

    private readonly ILogger<CentralErrorNotificationService> _logger;
    private readonly TimeSpan _cooldownWindow;
    private readonly ConcurrentDictionary<string, DateTime> _lastShownBySignature = new(StringComparer.Ordinal);
    private int _isDialogActive;

    public CentralErrorNotificationService(
        ILogger<CentralErrorNotificationService> logger,
        TimeSpan? cooldownWindow = null)
    {
        _logger = logger;
        _cooldownWindow = cooldownWindow ?? TimeSpan.FromSeconds(20);
    }

    public int SuppressedDuplicateCount { get; private set; }
    public int ShownDialogCount { get; private set; }

    public void HandleException(
        Exception exception,
        string source,
        bool isFatal = false,
        Action<string, string>? notifyUser = null)
    {
        var root = GetInnermost(exception);
        var signature = BuildSignature(exception, root);
        var sanitizedDetail = RedactSensitiveDetails($"{exception.GetType().Name}: {exception.Message} | Inner: {root.GetType().Name}: {root.Message}");

        if (isFatal)
        {
            _logger.LogCritical(exception, "Fatal error in {Source}: {Summary}", source, sanitizedDetail);
        }
        else
        {
            _logger.LogError(exception, "Handled exception in {Source}: {Summary}", source, sanitizedDetail);
        }

        if (notifyUser is null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (!isFatal &&
            _lastShownBySignature.TryGetValue(signature, out var lastShown) &&
            (now - lastShown) < _cooldownWindow)
        {
            SuppressedDuplicateCount++;
            return;
        }

        if (Interlocked.CompareExchange(ref _isDialogActive, 1, 0) != 0)
        {
            SuppressedDuplicateCount++;
            return;
        }

        try
        {
            _lastShownBySignature[signature] = now;
            ShownDialogCount++;
            var friendlyMessage = BuildUserMessage(root, isFatal);
            var title = isFatal ? "APZZ ULTIMATE — Critical Error" : "APZZ ULTIMATE — Notice";
            notifyUser(title, friendlyMessage);
        }
        finally
        {
            Interlocked.Exchange(ref _isDialogActive, 0);
        }
    }

    public string RedactSensitiveDetails(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        return SensitivePairRegex.Replace(input, "$1=[REDACTED]");
    }

    private static Exception GetInnermost(Exception ex)
    {
        var cur = ex;
        while (cur.InnerException is not null)
        {
            cur = cur.InnerException;
        }
        return cur;
    }

    private string BuildSignature(Exception outer, Exception inner) =>
        $"{outer.GetType().FullName}|{inner.GetType().FullName}|{RedactSensitiveDetails(inner.Message)}";

    private string BuildUserMessage(Exception root, bool isFatal)
    {
        var clean = RedactSensitiveDetails(root.Message);
        if (clean.Length > 260) clean = clean[..260] + "...";
        return isFatal
            ? $"A critical error occurred and settings are being safely restored:\n{clean}"
            : $"An operation encountered an error and recovered safely:\n{clean}";
    }
}
