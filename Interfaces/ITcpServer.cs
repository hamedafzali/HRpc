using System.Threading;
using System.Threading.Tasks;

namespace HRpc.Interfaces
{
    /// <summary>An <see cref="IServer"/> over TCP.</summary>
    public interface ITcpServer : IServer
    {
        Task StartAsync(int port, CancellationToken cancellationToken = default);
    }
}
