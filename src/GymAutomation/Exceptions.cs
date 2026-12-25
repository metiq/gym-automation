using System.Net;

namespace GymAutomation;

/// <summary>Base for every error a partner connector or client raises. Messages never contain passwords or tokens.</summary>
public class PartnerException : Exception
{
    /// <summary>Creates the exception.</summary>
    public PartnerException(string partner, string message, Exception? innerException = null) : base(message, innerException) =>
        Partner = partner;

    /// <summary>Partner the error came from.</summary>
    public string Partner { get; }
}

/// <summary>
/// Base for login and access problems. Catch the specific subclasses to decide what to show the user;
/// this base is thrown directly only for problems that fit none of them.
/// </summary>
public class PartnerAuthenticationException : PartnerException
{
    /// <summary>Creates the exception.</summary>
    public PartnerAuthenticationException(string partner, string message, Exception? innerException = null)
        : base(partner, message, innerException) { }
}

/// <summary>The partner refused the username or password. Ask the user to check them.</summary>
public sealed class PartnerInvalidCredentialsException : PartnerAuthenticationException
{
    /// <summary>Creates the exception.</summary>
    public PartnerInvalidCredentialsException(string partner, string message, Exception? innerException = null)
        : base(partner, message, innerException) { }
}

/// <summary>The account needs a second login step (code by SMS, email, app) that the library cannot complete.</summary>
public sealed class PartnerTwoFactorRequiredException : PartnerAuthenticationException
{
    /// <summary>Creates the exception.</summary>
    public PartnerTwoFactorRequiredException(string partner, string message, Exception? innerException = null)
        : base(partner, message, innerException) { }
}

/// <summary>Login worked, but the account cannot read check-ins (for example a member account instead of the gym's).</summary>
public sealed class PartnerAccountNotSupportedException : PartnerAuthenticationException
{
    /// <summary>Creates the exception.</summary>
    public PartnerAccountNotSupportedException(string partner, string message, Exception? innerException = null)
        : base(partner, message, innerException) { }
}

/// <summary>
/// The partner no longer accepts the token (it expired, was revoked, or the password changed).
/// Ask the user to log in again and store the new token.
/// </summary>
public sealed class PartnerTokenRejectedException : PartnerAuthenticationException
{
    /// <summary>Creates the exception.</summary>
    public PartnerTokenRejectedException(string partner, string message, Exception? innerException = null)
        : base(partner, message, innerException) { }
}

/// <summary>
/// The partner could not be reached, failed, or answered in a way the provider does not understand.
/// Never means the credentials or token are wrong.
/// </summary>
public sealed class PartnerApiException : PartnerException
{
    /// <summary>Creates the exception.</summary>
    public PartnerApiException(string partner, string message, HttpStatusCode? statusCode = null, bool isTransient = false, Exception? innerException = null)
        : base(partner, message, innerException)
    {
        StatusCode = statusCode;
        IsTransient = isTransient;
    }

    /// <summary>HTTP status the partner answered with, when there was a response.</summary>
    public HttpStatusCode? StatusCode { get; }

    /// <summary>Whether retrying later may succeed: network failures, timeouts, 408, 429 and 5xx answers.</summary>
    public bool IsTransient { get; }

    /// <summary>For providers: the partner answered successfully, but not in the expected shape (the portal may have changed).</summary>
    public static PartnerApiException UnexpectedShape(string partner, string what, string detail) =>
        new(partner, $"{partner} answered {what} in an unexpected shape ({detail}). The portal may have changed.");

    /// <summary>Whether an HTTP status is worth retrying later.</summary>
    public static bool IsTransientStatus(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || ((int)status >= 500 && status != HttpStatusCode.NotImplemented);
}
