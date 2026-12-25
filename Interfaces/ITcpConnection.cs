using System.Threading;
using System.Threading.Tasks;

namespace HRpc.Interfaces
{
    /// <summary>An <see cref="IConnection"/> over TCP.</summary>
    public interface ITcpConnection : IConnection
    {
        Task ConnectAsync(string host, int port, CancellationToken cancellationToken = default);
    }
}
