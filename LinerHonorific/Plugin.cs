using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LinerHonorific;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/linertitle";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private readonly Configuration config;
    private readonly TitleController controller;
    private readonly WindowSystem windows = new("LinerHonorific");
    private readonly ConfigWindow configWindow;

    public Plugin()
    {
        config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        config.Migrate();

        controller = new TitleController(config);
        configWindow = new ConfigWindow(config, controller);
        windows.AddWindow(configWindow);

        CommandManager.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "Turn the Liner song title on/off. \"/linertitle config\" opens the settings.",
        });

        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += configWindow.Toggle;
        PluginInterface.UiBuilder.OpenMainUi += configWindow.Toggle;
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "config":
            case "settings":
                configWindow.Toggle();
                return;
            case "on":
                config.Enabled = true;
                break;
            case "off":
                config.Enabled = false;
                break;
            default:
                config.Enabled = !config.Enabled;
                break;
        }
        config.Save();
        controller.SettingsChanged();
        Chat.Print($"Liner song title {(config.Enabled ? "on" : "off")}.", "LinerHonorific");
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.OpenMainUi -= configWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= configWindow.Toggle;
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        CommandManager.RemoveHandler(Command);
        windows.RemoveAllWindows();
        controller.Dispose();
    }
}
