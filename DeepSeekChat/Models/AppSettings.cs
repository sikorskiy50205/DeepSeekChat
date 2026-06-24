namespace DeepSeekChat.Models;

public class AppSettings
{
    public DeepSeekSettings DeepSeek { get; set; } = new();
    public AppUISettings App { get; set; } = new();
}

public class DeepSeekSettings
{
    public string ApiKey { get; set; } = "";
    public string BaseUrl { get; set; } = "https://api.deepseek.com";
    public string DefaultModel { get; set; } = "deepseek-v4-flash";
    public List<string> Models { get; set; } = ["deepseek-v4-flash", "deepseek-v4-pro"];
    public string DefaultMode { get; set; } = "chat";
}

public class AppUISettings
{
    public string Theme { get; set; } = "dark";
    public int LeftPanelWidth { get; set; } = 250;
}
