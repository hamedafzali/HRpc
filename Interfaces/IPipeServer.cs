using System.Threading;
using System.Threading.Tasks;

namespace HRpc.Interfaces
{
    /// <summary>An <see cref="IServer"/> over a named pipe.</summary>
    public interface IPipeServer : IServer
    {
        Task StartAsync(string pipeName, CancellationToken cancellationToken = default);
    }
}
