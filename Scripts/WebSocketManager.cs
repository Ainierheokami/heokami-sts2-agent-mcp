using System;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using MegaCrit.Sts2.Core.Logging;

namespace Heokami.Scripts;

public class WebSocketManager
{
    private static WebSocketManager? _instance;
    public static WebSocketManager Instance => _instance ??= new WebSocketManager();

    private HttpListener? _listener;
    private readonly ConcurrentDictionary<string, WebSocket> _clients = new();
    private CancellationTokenSource? _cancellationTokenSource;


    public void Start(int port = 57542)
    {
        _cancellationTokenSource = new CancellationTokenSource();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{port}/");
        _listener.Start();
        
        Log.Info($"WebSocket Server started on ws://localhost:{port}/");

        Task.Run(() => AcceptClientsAsync(_cancellationTokenSource.Token));
    }

    public void Stop()
    {
        _cancellationTokenSource?.Cancel();
        _listener?.Stop();
        
        foreach (var ws in _clients.Values)
        {
            if (ws.State == WebSocketState.Open)
            {
                ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Server stopping", CancellationToken.None).Wait();
            }
        }
        _clients.Clear();
        Log.Info("WebSocket Server stopped.");
    }

    private async Task AcceptClientsAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var context = await _listener!.GetContextAsync();
                if (context.Request.IsWebSocketRequest)
                {
                    var wsContext = await context.AcceptWebSocketAsync(null);
                    var clientId = Guid.NewGuid().ToString();
                    _clients.TryAdd(clientId, wsContext.WebSocket);
                    
                    Log.Info($"Client {clientId} connected.");
                    
                    Godot.Callable.From((Action)(() => AgentActionExecutor.PushCurrentState())).CallDeferred();
                    
                    _ = Task.Run(() => HandleClientAsync(clientId, wsContext.WebSocket, token));
                }
                else
                {
                    context.Response.StatusCode = 400;
                    context.Response.Close();
                }
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    Log.Error($"Error accepting client: {ex.Message}");
                }
            }
        }
    }

    private async Task HandleClientAsync(string clientId, WebSocket webSocket, CancellationToken token)
    {
        var buffer = new byte[1024 * 4];
        
        try
        {
            while (webSocket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                var result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var message = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    AgentActionExecutor.EnqueueCommand(message);
                    Log.Debug($"Received from {clientId}: {message}");
                }
                else if (result.MessageType == WebSocketMessageType.Close)
                {
                    await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Client closed", token);
                }
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                Log.Error($"Client {clientId} exception: {ex.Message}");
        }
        finally
        {
            _clients.TryRemove(clientId, out _);
            Log.Info($"Client {clientId} disconnected.");
        }
    }

    public void BroadcastMessage(string message)
    {
        var buffer = Encoding.UTF8.GetBytes(message);
        var segment = new ArraySegment<byte>(buffer);

        foreach (var client in _clients)
        {
            if (client.Value.State == WebSocketState.Open)
            {
                client.Value.SendAsync(segment, WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
    }
}
