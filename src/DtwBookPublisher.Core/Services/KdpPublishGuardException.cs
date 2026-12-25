namespace DtwBookPublisher.Core.Services;

/// <summary>
/// Raised whenever a safety interlock blocks an unsafe KDP automation action
/// (such as attempting to publish while StopBeforePublish/DryRun is active,
/// storing a browser profile inside a Git checkout, or using unverified selectors).
/// </summary>
public sealed class KdpPublishGuardException : InvalidOperationException
{
    public KdpPublishGuardException(string message) : base(message)
    {
    }
}
