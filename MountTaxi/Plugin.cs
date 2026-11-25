using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace MountTaxi;

public sealed class Plugin : IDalamudPlugin
{
    private static readonly string[] Commands = ["/mounttaxi", "/taxi"];

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IDtrBar DtrBar { get; private set; } = null!;
    [PluginService] internal static IPartyList PartyList { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private readonly Configuration config;
    private readonly Taxi taxi;
    private readonly WindowSystem windows = new("MountTaxi");
    private readonly ConfigWindow configWindow;

    public Plugin()
    {
        config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        taxi = new Taxi(config, new Ipc());
        configWindow = new ConfigWindow(config);
        windows.AddWindow(configWindow);
        windows.AddWindow(new MapButton(taxi));

        foreach (var command in Commands)
        {
            CommandManager.AddHandler(command, new CommandInfo(OnCommand)
            {
                HelpMessage = command == Commands[0]
                    ? "Travel to your map flag. \"stop\" cancels a ride, \"config\" opens settings."
                    : "Short alias for /mounttaxi.",
            });
        }

        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += configWindow.Toggle;
        PluginInterface.UiBuilder.OpenMainUi += configWindow.Toggle;
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "":
            case "go":
                taxi.Start(auto: false);
                break;
            case "stop":
                if (taxi.Active)
                    taxi.Stop("Ride cancelled.");
                else
                    Taxi.Notify("No ride in progress.");
                break;
            case "config":
            case "settings":
                configWindow.Toggle();
                break;
            default:
                Taxi.Error($"Unknown option \"{args.Trim()}\". Use {command}, {command} stop or {command} config.");
                break;
        }
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.OpenMainUi -= configWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= configWindow.Toggle;
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        foreach (var command in Commands)
            CommandManager.RemoveHandler(command);
        windows.RemoveAllWindows();
        taxi.Dispose();
    }
}
