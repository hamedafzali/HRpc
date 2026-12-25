using System;

namespace HRpc.Interfaces
{
    [Obsolete("Adds nothing to IPipeConnection and will be removed in 3.0. Use IPipeConnection instead.")]
    public interface IPipeClient : IPipeConnection
    {
        // Could add pipe client-specific methods here if needed
    }
}
