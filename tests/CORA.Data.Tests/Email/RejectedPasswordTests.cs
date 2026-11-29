using CORA.Data.Email;

namespace CORA.Data.Tests.Email;

// A refused password isn't sent again for a while; a new one is (Joe 2026-11-28).
public class RejectedPasswordTests
{
    private static readonly DateTime Now = new(2026, 11, 28, 22, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_refused_password_is_paused_for_half_an_hour()
    {
        var user = $"paused-{Guid.NewGuid():N}@x.com";
        MailKitEmailService.RecordRejectedPassword(user, "old", Now);

        Assert.Equal(Now + MailKitEmailService.RejectedPasswordPause, MailKitEmailService.PasswordPausedUntil(user, "old", Now.AddMinutes(1)));
        Assert.Equal(Now + MailKitEmailService.RejectedPasswordPause, MailKitEmailService.PasswordPausedUntil(user.ToUpperInvariant(), "old", Now.AddMinutes(29)));
        Assert.Null(MailKitEmailService.PasswordPausedUntil(user, "old", Now.AddMinutes(30)));
    }

    [Fact]
    public void A_new_password_is_tried_at_once()
    {
        var user = $"new-{Guid.NewGuid():N}@x.com";
        MailKitEmailService.RecordRejectedPassword(user, "old", Now);

        Assert.Null(MailKitEmailService.PasswordPausedUntil(user, "new", Now.AddMinutes(1)));
        Assert.Null(MailKitEmailService.PasswordPausedUntil($"other-{Guid.NewGuid():N}@x.com", "old", Now.AddMinutes(1)));
    }

    [Fact]
    public void A_successful_sign_in_forgets_the_refusal()
    {
        var user = $"ok-{Guid.NewGuid():N}@x.com";
        MailKitEmailService.RecordRejectedPassword(user, "pw", Now);

        MailKitEmailService.ForgetRejectedPassword(user);

        Assert.Null(MailKitEmailService.PasswordPausedUntil(user, "pw", Now.AddMinutes(1)));
    }

    [Fact]
    public void The_exception_is_a_refused_sign_in()
    {
        var ex = new MailPasswordRejectedException("a@x.com", Now);
        Assert.IsAssignableFrom<MailKit.Security.AuthenticationException>(ex);
        Assert.Equal(Now, ex.RetryAfterUtc);
    }
}
