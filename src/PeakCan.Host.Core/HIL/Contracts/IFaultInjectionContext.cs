using PeakCan.HIL.Core.HIL.Contracts;
namespace PeakCan.Host.Core.HIL.Contracts;

/// <summary>
/// Optional interface for IAssertionContext implementations that support fault injection.
/// Implemented by Infrastructure layer; Core layer checks via cast.
/// </summary>
public interface IFaultInjectionContext
{
    /// <summary>Add a send-path fault rule. Returns a disposable handle for removal.</summary>
    IDisposable AddFault(FaultRule fault, string? channelName = null);

    /// <summary>Add a receive-path fault rule. Returns a disposable handle for removal.</summary>
    IDisposable AddReceiveFault(FaultRule fault, string? channelName = null);

    /// <summary>Tag a fault handle with an ID for targeted clearing.</summary>
    void TagFault(string faultId, IDisposable handle);

    /// <summary>Remove all faults, or only those matching the given ID.</summary>
    void ClearFaults(string? faultId = null);
}
