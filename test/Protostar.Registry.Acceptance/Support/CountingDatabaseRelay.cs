using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>A TCP relay on loopback in front of the run's Postgres that counts the connections opened through it.</summary>
/// <remarks>
/// For showing that a request never reached the database: a paused Aurora wakes on the connection attempt itself, so a count of
/// queries would not do. <see cref="ConnectionString"/> turns pooling off, so nothing a request does can reuse a
/// connection opened before and stay uncounted.
/// </remarks>
public sealed class CountingDatabaseRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _host;
    private readonly int _port;
    private readonly Task _accepting;
    private int _connections;
    private int _open;

    /// <param name="connectionString">The connection string of the database to relay to.</param>
    public CountingDatabaseRelay(string connectionString)
    {
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        (_host, _port) = (target.Host!, target.Port);
        _listener.Start();
        ConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Host = IPAddress.Loopback.ToString(),
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
            Pooling = false,
        }.ConnectionString;
        _accepting = AcceptAsync();
    }

    /// <summary>The database's connection string, through this relay and without pooling.</summary>
    public string ConnectionString { get; }

    /// <summary>How many connections have been opened through the relay.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>How many of them are still open.</summary>
    public int Open => Volatile.Read(ref _open);

    /// <summary>Whether the database is still waking: a connection is accepted and hears nothing until this is false again, as with a paused Aurora.</summary>
    public bool Asleep { get; set; }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                Interlocked.Increment(ref _open);
                _ = RelayAsync(client);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using (client)
        using (var server = new TcpClient())
        {
            try
            {
                while (Asleep)
                    await Task.Delay(20, _stop.Token);
                await server.ConnectAsync(_host, _port, _stop.Token);
                var (near, far) = (client.GetStream(), server.GetStream());
                // Either side closing ends the connection; disposing both ends the other copy.
                await Task.WhenAny(near.CopyToAsync(far, _stop.Token), far.CopyToAsync(near, _stop.Token));
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.Decrement(ref _open);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _accepting;
        _listener.Stop();
        _stop.Dispose();
    }
}
