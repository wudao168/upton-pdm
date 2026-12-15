using System.Net.Sockets;
using MySqlConnector;

namespace Upton.Pdm.Infrastructure;

public static class MySqlReadResilience
{
    public static bool IsCommandTimeout(Exception error) =>
        error is MySqlException { ErrorCode: MySqlErrorCode.CommandTimeoutExpired };

    // 读取结果集时驱动也可能直接抛出 SocketException。不要将拒绝授权、SQL 错误、
    // 命令超时或业务层包装的失败当作可重新建立的连接。
    public static bool IsConnectionFailure(Exception error) => error switch
    {
        MySqlException { ErrorCode: MySqlErrorCode.UnableToConnectToHost } => true,
        MySqlException { Number: 2002 or 2003 or 2006 or 2013 or 2055 } => true,
        MySqlException { Number: 0, InnerException: { } inner } => IsConnectionFailure(inner),
        IOException { InnerException: SocketException socket } => IsConnectionFailure(socket),
        SocketException socket => socket.SocketErrorCode is SocketError.ConnectionReset
            or SocketError.ConnectionAborted or SocketError.ConnectionRefused or SocketError.TimedOut
            or SocketError.NetworkDown or SocketError.NetworkReset or SocketError.NetworkUnreachable
            or SocketError.HostUnreachable or SocketError.NotConnected or SocketError.Shutdown,
        _ => false
    };
}
