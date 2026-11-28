using System;
using Dalamud.Game;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace NaturalPose;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private static readonly string[] Commands = ["/naturalpose", "/npose"];

    private readonly Configuration config;
    private readonly PoseState state = new();
    private readonly PosingEngine engine;
    private readonly WindowSystem windows = new("NaturalPose");
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        engine = new PosingEngine(config, state);

        mainWindow = new MainWindow(config, state, () => engine.Error);
        windows.AddWindow(mainWindow);
        windows.AddWindow(new OverlayWindow(config, state));

        foreach (var command in Commands)
            CommandManager.AddHandler(command, new CommandInfo((_, _) => mainWindow.Toggle())
            {
                HelpMessage = "Open the Natural Pose window.",
            });

        // Dalamud hides plugin windows in GPose unless told otherwise, and GPose is the only place this works.
        PluginInterface.UiBuilder.DisableGposeUiHide = true;
        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi += mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += mainWindow.Toggle;
        Framework.Update += OnUpdate;
    }

    private bool wasGposing;

    private void OnUpdate(IFramework framework)
    {
        var gposing = ClientState.IsGPosing;
        if (gposing && !wasGposing && config.OpenOnGpose)
            mainWindow.IsOpen = true;
        wasGposing = gposing;
    }

    public void Dispose()
    {
        Framework.Update -= OnUpdate;
        PluginInterface.UiBuilder.OpenConfigUi -= mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenMainUi -= mainWindow.Toggle;
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        foreach (var command in Commands)
            CommandManager.RemoveHandler(command);
        windows.RemoveAllWindows();
        engine.Dispose();
    }
}
