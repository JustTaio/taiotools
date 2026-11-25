using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace TimelineTheater;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/xvideo";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private readonly Configuration config;
    private readonly XClient client;
    private readonly VideoPlayer player;
    private readonly Playlist playlist;
    private readonly WindowSystem windows = new("TimelineTheater");
    private readonly MainWindow mainWindow;
    private readonly SettingsWindow settingsWindow;

    public Plugin()
    {
        config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        client = new XClient(config);
        player = new VideoPlayer();
        playlist = new Playlist(config, client, player);

        settingsWindow = new SettingsWindow(config, client, playlist);
        mainWindow = new MainWindow(config, client, player, playlist, settingsWindow);
        windows.AddWindow(mainWindow);
        windows.AddWindow(settingsWindow);

        ApplyUiHide(config);

        CommandManager.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the X timeline video player. \"/xvideo settings\" opens the settings.",
        });

        Framework.Update += OnUpdate;
        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi += mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += settingsWindow.Toggle;
    }

    // The user's own hide-UI toggle is left alone.
    internal static void ApplyUiHide(Configuration config)
    {
        var ui = PluginInterface.UiBuilder;
        ui.DisableCutsceneUiHide = config.KeepVisible;
        ui.DisableGposeUiHide = config.KeepVisible;
        ui.DisableAutomaticUiHide = config.KeepVisible;
    }

    private void OnCommand(string command, string args)
    {
        if (args.Trim().Equals("settings", System.StringComparison.OrdinalIgnoreCase))
            settingsWindow.Toggle();
        else
            mainWindow.Toggle();
    }

    private void OnUpdate(IFramework framework)
    {
        playlist.Update();

        var mute = config.Muted || (config.MuteInCombat && Condition[ConditionFlag.InCombat]);
        player.ApplyAudio(config.Volume, mute);
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.OpenConfigUi -= settingsWindow.Toggle;
        PluginInterface.UiBuilder.OpenMainUi -= mainWindow.Toggle;
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        Framework.Update -= OnUpdate;
        CommandManager.RemoveHandler(Command);
        windows.RemoveAllWindows();

        playlist.Dispose();
        player.Dispose();
        client.Dispose();
    }
}
