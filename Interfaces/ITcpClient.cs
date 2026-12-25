using System;
using System.Threading.Tasks;

namespace HRpc.Interfaces
{
    [Obsolete("Adds nothing to ITcpConnection and will be removed in 3.0. Use ITcpConnection instead.")]
    public interface ITcpClient : ITcpConnection
    {
        // Could add client-specific methods here if needed
    }
}
