namespace secretaryLLMback.Services.Tts;

public interface IVoiceService
{
    Task<Stream> SpeakAsync(string text, string voice = "es-CO-GonzaloNeural", CancellationToken ct = default);
}
