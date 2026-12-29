namespace PepperDash.Essentials.Core.Mock;

/// <summary>What became of a command sent to a device's mock behaviors.</summary>
public enum MockCommandResult
{
    /// <summary>The device isn't in mock mode. Call the real method.</summary>
    NotMocked,
    /// <summary>A behavior handled the command. Don't call the real method.</summary>
    Handled,
    /// <summary>The device is mocked, but none of its behaviors handles this command.</summary>
    NotHandled,
    /// <summary>The device is mocked. A behavior threw on the command (it was logged) and no other handled it.</summary>
    Failed,
}
