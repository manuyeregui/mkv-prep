namespace MkvPrep.Core;

/// <summary>Controls the verification choice of one execution until verification starts.</summary>
public sealed class ProcessingExecutionControl
{
    private readonly object gate = new();
    private VerificationMode verification;
    private bool started;
    private bool locked;
    private string? fullUnavailableReason;
    private string? verificationChangeError;

    public ProcessingExecutionControl(VerificationMode initialVerification)
    {
        if (!Enum.IsDefined(initialVerification)) throw new ArgumentOutOfRangeException(nameof(initialVerification));
        verification = initialVerification;
    }

    public VerificationMode Verification { get { lock (gate) return verification; } }
    public bool CanChangeVerification { get { lock (gate) return started && !locked; } }
    public bool CanSelectVerification(VerificationMode mode)
    {
        lock (gate) return started && !locked && (mode != VerificationMode.Full || fullUnavailableReason is null);
    }
    public string? VerificationChangeError { get { lock (gate) return verificationChangeError; } }

    public bool TrySetVerificationMode(VerificationMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        lock (gate)
        {
            if (!started && !locked)
            {
                verificationChangeError = "Verification can be changed once the job has started and available modes have been checked.";
                return false;
            }
            if (locked)
            {
                verificationChangeError = "Verification has already started, or this job has ended.";
                return false;
            }
            if (mode == VerificationMode.Full && fullUnavailableReason is not null)
            {
                verificationChangeError = fullUnavailableReason;
                return false;
            }

            verification = mode;
            verificationChangeError = fullUnavailableReason;
            return true;
        }
    }

    internal VerificationMode Begin(PlanValidation fullValidation)
    {
        lock (gate)
        {
            if (started || locked) throw new InvalidOperationException("An execution control can only be used for one job.");
            started = true;
            verificationChangeError = null;
            if (!fullValidation.IsValid)
            {
                fullUnavailableReason = "Full verification is not available for this job. " +
                    string.Join(" ", fullValidation.Errors);
                verificationChangeError = fullUnavailableReason;
            }
            return verification;
        }
    }

    internal VerificationMode LockVerification()
    {
        lock (gate)
        {
            locked = true;
            return verification;
        }
    }

    internal void Complete()
    {
        lock (gate) locked = true;
    }
}
