namespace TrayPrecise.Core.Errors;

public abstract class TrayPreciseException : Exception
{
    protected TrayPreciseException(string message, Exception? inner = null)
        : base(message, inner) { }

    public abstract string Code { get; }
}

public sealed class ConfigurationException : TrayPreciseException
{
    public ConfigurationException(string message, Exception? inner = null)
        : base(message, inner) { }
    public override string Code => "CONFIG_INVALID";
}

public sealed class NativeCallException : TrayPreciseException
{
    public NativeCallException(string message, Exception? inner = null)
        : base(message, inner) { }
    public override string Code => "NATIVE_CALL_FAILED";
}

/// <summary>
/// Identity conflict: two icons claim the same key but differ in pid/path.
/// Rule engine must refuse rather than guess.
/// </summary>
public sealed class IdentityConflictException : TrayPreciseException
{
    public IdentityConflictException(string message, Exception? inner = null)
        : base(message, inner) { }
    public override string Code => "IDENTITY_CONFLICT";
}

public sealed class HelperUnavailableException : TrayPreciseException
{
    public HelperUnavailableException(string message, Exception? inner = null)
        : base(message, inner) { }
    public override string Code => "HELPER_UNAVAILABLE";
}
