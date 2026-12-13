using Registration.Api.Domain;
using Xunit;

namespace Registration.UnitTests;

public class RegistrationStateMachineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CreatePending_InitializesPendingState()
    {
        var reg = Registration.Api.Domain.Registration.CreatePending(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "idem-1", Now);

        Assert.Equal(RegistrationStatus.Pending, reg.Status);
        Assert.Equal("idem-1", reg.IdempotencyKey);
        Assert.Equal(Now, reg.CreatedAt);
    }

    [Fact]
    public void ValidLifecycle_PendingToConfirmedToCancellingToCancelled_Succeeds()
    {
        var reg = Registration.Api.Domain.Registration.CreatePending(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, Now);

        reg.Confirm(Now.AddSeconds(1));
        Assert.Equal(RegistrationStatus.Confirmed, reg.Status);

        reg.BeginCancel(Now.AddSeconds(2));
        Assert.Equal(RegistrationStatus.Cancelling, reg.Status);

        reg.CompleteCancel(Now.AddSeconds(3));
        Assert.Equal(RegistrationStatus.Cancelled, reg.Status);
    }

    [Fact]
    public void Reject_FromPending_Succeeds()
    {
        var reg = Registration.Api.Domain.Registration.CreatePending(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, Now);

        reg.Reject(Now.AddSeconds(1));
        Assert.Equal(RegistrationStatus.Rejected, reg.Status);
    }

    [Fact]
    public void IllegalTransitions_ThrowInvalidOperationException()
    {
        var reg = Registration.Api.Domain.Registration.CreatePending(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, Now);

        Assert.Throws<InvalidOperationException>(() => reg.BeginCancel(Now));
        Assert.Throws<InvalidOperationException>(() => reg.CompleteCancel(Now));

        reg.Reject(Now.AddSeconds(1));
        Assert.Throws<InvalidOperationException>(() => reg.Confirm(Now.AddSeconds(2)));
    }
}
