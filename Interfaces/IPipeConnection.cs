using System.Threading;
using System.Threading.Tasks;

namespace HRpc.Interfaces
{
    /// <summary>An <see cref="IConnection"/> over a named pipe.</summary>
    public interface IPipeConnection : IConnection
    {
        Task ConnectAsync(string pipeName, CancellationToken cancellationToken = default);
    }
}
