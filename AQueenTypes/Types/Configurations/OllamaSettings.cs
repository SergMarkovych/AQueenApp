namespace AQueen.Types.Configurations
{
    public class OllamaSettings
    {
        public string BaseUrl { get; set; } = "http://localhost:11434";

        public string Model { get; set; } = "qwen3-vl:8b";
    }

    public class ModelGatewayOptions
    {
        // "anthropic" | "ollama". See docs/adr/0007-ollama-as-optional-provider.md.
        public string Provider { get; set; } = "anthropic";
    }
}
