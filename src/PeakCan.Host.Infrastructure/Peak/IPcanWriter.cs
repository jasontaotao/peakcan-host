using Peak.Can.Basic.BackwardCompatibility;

namespace PeakCan.Host.Infrastructure.Peak;

/// <summary>Abstraction over PCANBasic.Write/WriteFD for confirmation-flow tests.</summary>
public interface IPcanWriter
{
    TPCANStatus WriteClassic(ushort handle, ref TPCANMsg message);
    TPCANStatus WriteFd(ushort handle, ref TPCANMsgFD message);
}

public sealed class PcanWriter : IPcanWriter
{
    public TPCANStatus WriteClassic(ushort handle, ref TPCANMsg message)
        => PCANBasic.Write(handle, ref message);

    public TPCANStatus WriteFd(ushort handle, ref TPCANMsgFD message)
        => PCANBasic.WriteFD(handle, ref message);
}
