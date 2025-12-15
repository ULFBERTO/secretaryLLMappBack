using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using secretaryLLMback.Services.Tts;

namespace secretaryLLMback.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class TtsController(IVoiceService tts) : ControllerBase
{
    public record SpeakRequest(string Text, string? Voice);

    [HttpPost("speak")]
    public async Task<IActionResult> Speak([FromBody] SpeakRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Text)) return BadRequest("Text is required");

        var voice = string.IsNullOrWhiteSpace(req.Voice) ? "es-CO-GonzaloNeural" : req.Voice;
        try
        {
            var stream = await tts.SpeakAsync(req.Text, voice, ct);
            return File(stream, "audio/mpeg", "speech.mp3");
        }
        catch (Exception ex)
        {
            return StatusCode(500, ex.Message);
        }
    }
}
