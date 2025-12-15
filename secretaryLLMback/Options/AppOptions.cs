namespace secretaryLLMback.Options;

public class AppOptions
{
    public bool RequireAppClientHeader { get; set; } = false;
    public string ClientHeaderName { get; set; } = "X-App-Client";
    public string ClientHeaderValue { get; set; } = "secretaryllm-android";
}
