using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Effortless.Cli;

public enum TranspileRetryKind
{
    None,
    HostNotFound,
    ConnectionRefused,
    ConnectionResetOrUnreachable,
    SslException,
    GatewayStatus,
    GatewayTimeout,
    BadRequestSslBody,
}

public sealed record TranspileRetryDecision(
    TranspileRetryKind Kind,
    bool ShouldRetry,
    bool ShouldAbort,
    TimeSpan Delay,
    string Message,
    ConsoleColor? MessageColor = null);

public sealed class RetryPolicy
{
    public const int MaxRetries = 10;
    public const int MaxConnectionRefused = 3;

    public static readonly TimeSpan ConnectionDelay = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan GatewayDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan AsyncPollDelay = TimeSpan.FromSeconds(3);

    public TranspileRetryDecision Classify(
        HttpRequestException exception,
        Uri targetUrl,
        string toolLabel,
        int retryAttempt,
        int connectionRefusedAttempt)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(targetUrl);

        var socketException = FindInnerException<SocketException>(exception);
        if (socketException?.SocketErrorCode == SocketError.HostNotFound
            || exception.Message.Contains("No such host", StringComparison.OrdinalIgnoreCase))
        {
            // A host that does not resolve has no workload to boot up, so
            // retrying only delays the failure.
            return new TranspileRetryDecision(
                TranspileRetryKind.HostNotFound,
                ShouldRetry: false,
                ShouldAbort: true,
                TimeSpan.Zero,
                $"[cli] [{toolLabel}] Host not found: {targetUrl.Host}. Not retrying: the host does not exist.",
                ConsoleColor.Red);
        }

        if (socketException?.SocketErrorCode == SocketError.ConnectionRefused)
        {
            if (connectionRefusedAttempt >= MaxConnectionRefused)
            {
                return new TranspileRetryDecision(
                    TranspileRetryKind.ConnectionRefused,
                    ShouldRetry: false,
                    ShouldAbort: true,
                    TimeSpan.Zero,
                    $"\nERROR: Connection refused {MaxConnectionRefused} times for: {targetUrl}\n"
                    + "The transpiler URL may be incorrect or the service is not deployed.\n"
                    + "If this tool has no PinnedVersion, add one to your project config or use -id to specify a version.",
                    ConsoleColor.Red);
            }

            return Retry(
                TranspileRetryKind.ConnectionRefused,
                ConnectionDelay,
                $"[{toolLabel}] Connection error ({socketException.SocketErrorCode}). Retrying in 6 seconds... (attempt {retryAttempt}/{MaxRetries})");
        }

        // A broken pipe (EPIPE, SocketError.Shutdown) while the job is being
        // written: the tool's side closed the connection before the whole job
        // arrived, so it was never received and sending it again is safe. On
        // 2026-12-02 it failed three builds and a grade in one day, each while a
        // large rulebook was being uploaded, and each passed when run again.
        if (socketException?.SocketErrorCode == SocketError.Shutdown)
        {
            return Retry(
                TranspileRetryKind.ConnectionResetOrUnreachable,
                ConnectionDelay,
                $"[{toolLabel}] Connection closed while the job was being sent (broken pipe). Retrying in 6 seconds... (attempt {retryAttempt}/{MaxRetries})");
        }

        if (socketException?.SocketErrorCode is SocketError.ConnectionReset
            or SocketError.NetworkUnreachable)
        {
            return Retry(
                TranspileRetryKind.ConnectionResetOrUnreachable,
                ConnectionDelay,
                $"[{toolLabel}] Connection error ({socketException.SocketErrorCode}). Retrying in 6 seconds... (attempt {retryAttempt}/{MaxRetries})");
        }

        if (FindInnerException<AuthenticationException>(exception) is not null
            || exception.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase))
        {
            return Retry(
                TranspileRetryKind.SslException,
                ConnectionDelay,
                $"[{toolLabel}] SSL connection error. Retrying in 6 seconds... (attempt {retryAttempt}/{MaxRetries})",
                ConsoleColor.Yellow);
        }

        return NoRetry();
    }

    public TranspileRetryDecision Classify(
        HttpStatusCode statusCode,
        string responseBody,
        string toolLabel,
        int retryAttempt)
    {
        // A 504 is not a tool that is not ready: the gateway handed the job to
        // the tool and stopped waiting for its answer, while the cook may still
        // be running. Sending the job again stacks a second copy on the same
        // replica and makes both slower (rulebook-to-xlsx, 2026-11-29), so the
        // step fails and says the tool was slow.
        if (statusCode == HttpStatusCode.GatewayTimeout)
        {
            return new TranspileRetryDecision(
                TranspileRetryKind.GatewayTimeout,
                ShouldRetry: false,
                ShouldAbort: true,
                TimeSpan.Zero,
                string.Empty,
                ConsoleColor.Red);
        }

        // 502 and 503: the gateway reached no replica that could take the job
        // (a cold boot), so it was never accepted and sending it again is safe.
        if (statusCode is HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable)
        {
            return Retry(
                TranspileRetryKind.GatewayStatus,
                GatewayDelay,
                $"[{toolLabel}] Remote transpiler not ready ({statusCode}). Retrying... (attempt {retryAttempt}/{MaxRetries})",
                ConsoleColor.Yellow);
        }

        if (statusCode == HttpStatusCode.BadRequest
            && (responseBody.Contains(
                    "SSL connection could not be established",
                    StringComparison.OrdinalIgnoreCase)
                || (responseBody.Contains("SSL", StringComparison.OrdinalIgnoreCase)
                    && responseBody.Contains("error", StringComparison.OrdinalIgnoreCase))))
        {
            return Retry(
                TranspileRetryKind.BadRequestSslBody,
                ConnectionDelay,
                $"[{toolLabel}] Remote transpiler SSL error. Retrying in 6 seconds... (attempt {retryAttempt}/{MaxRetries})",
                ConsoleColor.Yellow);
        }

        return NoRetry();
    }

    public static string GatewayTimeoutMessage(string toolLabel, TimeSpan waited) =>
        $"The remote transpiler '{toolLabel}' was still working when the gateway gave up after "
        + $"{waited.TotalSeconds:0} s (504 Gateway Timeout). The tool was slow, not down. "
        + "The job was not sent again: it may still be running there, and a second copy would only slow both.";

    public static string RetriesExhaustedMessage(Uri targetUrl) =>
        $"\nERROR: Failed to connect to transpiler after {MaxRetries} attempts: {targetUrl}";

    private static TranspileRetryDecision Retry(
        TranspileRetryKind kind,
        TimeSpan delay,
        string message,
        ConsoleColor? color = null) =>
        new(
            kind,
            ShouldRetry: true,
            ShouldAbort: false,
            delay,
            message,
            color);

    private static TranspileRetryDecision NoRetry() =>
        new(
            TranspileRetryKind.None,
            ShouldRetry: false,
            ShouldAbort: false,
            TimeSpan.Zero,
            string.Empty);

    private static T FindInnerException<T>(Exception exception)
        where T : Exception
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }
}
