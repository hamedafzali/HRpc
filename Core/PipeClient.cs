using System;
using HRpc.Interfaces;

namespace HRpc.Core
{
    [Obsolete("Adds nothing to PipeConnection and will be removed in 3.0. Use PipeConnection instead.")]
    public class PipeClientWrapper : PipeConnection, IPipeClient
    {
        // Inherits everything from PipeConnection
        // Can extend with client-specific features if needed
    }
}
