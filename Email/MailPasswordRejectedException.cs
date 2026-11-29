namespace CORA.Data.Email;

/// <summary>
/// The mail server refused the password goCORA has for an account (Joe 2026-11-28). Derives from
/// MailKit's <see cref="MailKit.Security.AuthenticationException"/>, so everything that handles a
/// refused sign-in handles this too. Also thrown without contacting the server while the same
/// password is paused (<see cref="RetryAfterUtc"/>): retrying a refused password in the background
/// is what makes a host's firewall block the user's whole internet address.
/// </summary>
public sealed class MailPasswordRejectedException : MailKit.Security.AuthenticationException
{
    public MailPasswordRejectedException(string userName, DateTime? retryAfterUtc, Exception? innerException = null)
        : base(retryAfterUtc is null
                ? $"The mail server refused the password for {userName}."
                : $"The mail server refused the password for {userName}; it isn't tried again before {retryAfterUtc:u} unless a new one is entered.",
            innerException!)
    {
        UserName = userName;
        RetryAfterUtc = retryAfterUtc;
    }

    public string UserName { get; }

    /// <summary>Set when goCORA didn't contact the server: the same password is paused until then.</summary>
    public DateTime? RetryAfterUtc { get; }
}
