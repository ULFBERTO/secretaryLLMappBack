namespace secretaryLLMback.Options;

public class LlmOptions
{
    public bool Enabled { get; set; } = false;
    public string Provider { get; set; } = ""; // e.g., DeepSeek
    public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";
    public string Model { get; set; } = "deepseek-chat";
    public double Temperature { get; set; } = 0.2;
    // Prefer ApiKeyFile; ApiKey can be used in CI/env.
    public string? ApiKey { get; set; }
    public string? ApiKeyFile { get; set; }
}
