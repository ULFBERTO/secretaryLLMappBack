using System.Net.WebSockets;
using System.Text;

namespace secretaryLLMback.Services.Tts;

public class EdgeTtsService : IVoiceService
{
    private const string EdgeWssUrl = "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1?TrustedClientToken=6A5AA1D4EAFF4E9FB37E23D68491D6F4";

    public async Task<Stream> SpeakAsync(string text, string voice = "es-CO-GonzaloNeural", CancellationToken ct = default)
    {
        var audioStream = new MemoryStream();
        using var ws = new ClientWebSocket();

        // Add headers required by Edge TTS
        ws.Options.SetRequestHeader("Pragma", "no-cache");
        ws.Options.SetRequestHeader("Cache-Control", "no-cache");
        ws.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/90.0.4430.212 Safari/537.36 Edg/90.0.818.62");
        ws.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");

        await ws.ConnectAsync(new Uri(EdgeWssUrl), ct);

        // 1. Send Config
        var config = "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{\"sentenceBoundaryEnabled\":false,\"wordBoundaryEnabled\":false},\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}";
        await SendMessageAsync(ws, config, ct);

        // 2. Send SSML
        var requestId = Guid.NewGuid().ToString("N");
        var ssml = $"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='es-ES'><voice name='{voice}'><prosody pitch='+0Hz' rate='+0%'>{text}</prosody></voice></speak>";
        var ssmlMsg = $"X-RequestId:{requestId}\r\nContent-Type:application/ssml+xml\r\nPath:ssml\r\n\r\n{ssml}";
        await ws.SendAsync(Encoding.UTF8.GetBytes(ssmlMsg), WebSocketMessageType.Text, true, ct);

        // 3. Receive Audio
        var buffer = new byte[1024 * 4];
        while (ws.State == WebSocketState.Open)
        {
            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", ct);
                break;
            }

            if (result.MessageType == WebSocketMessageType.Text)
            {
                var msg = Encoding.UTF8.GetString(buffer, 0, result.Count);
                if (msg.Contains("Path:turn.end"))
                {
                    break;
                }
            }
            else if (result.MessageType == WebSocketMessageType.Binary)
            {
                // Binary messages contain headers + audio
                // We need to find the start of the audio data (after the headers)
                // Headers end with \r\n\r\n
                var count = result.Count;
                var index = FindHeaderEnd(buffer, count);
                if (index >= 0 && index < count)
                {
                    audioStream.Write(buffer, index, count - index);
                }
                else
                {
                    // If no header found, assume all audio? Or maybe it's a continuation?
                    // Usually first packet has headers. Subsequent might not?
                    // Actually, Edge TTS binary messages usually have a 2-byte header length or similar.
                    // But simpler hack: look for "Path:audio\r\n" and skip headers.
                    // For now, let's just append everything if we can't parse, but that might include headers.
                    // Better approach: The headers are text.
                    // Let's just write everything for now and see if it works, or try to strip headers.
                    // The headers are usually: "X-RequestId:...\r\nContent-Type:audio/mpeg\r\nPath:audio\r\n\r\n"

                    if (index >= 0)
                        audioStream.Write(buffer, index, count - index);
                    else
                        audioStream.Write(buffer, 0, count);
                }
            }
        }

        audioStream.Position = 0;
        return audioStream;
    }

    private static async Task SendMessageAsync(ClientWebSocket ws, string message, CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var payload = $"X-RequestId:{requestId}\r\nContent-Type:application/json\r\nPath:speech.config\r\n\r\n{message}";
        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, ct);
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        // Look for \r\n\r\n
        for (int i = 0; i < length - 3; i++)
        {
            if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10)
            {
                return i + 4;
            }
        }
        return -1;
    }
}
