using System;
using HRpc.Interfaces;

namespace HRpc.Core
{
    [Obsolete("Adds nothing to TcpConnection and will be removed in 3.0. Use TcpConnection instead.")]
    public class TcpClientWrapper : TcpConnection, ITcpClient
    {
        // Inherits everything from TcpConnection
        // Can extend with client-specific features if needed
    }
}
