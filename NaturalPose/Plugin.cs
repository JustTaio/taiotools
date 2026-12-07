using System;
using Dalamud.Game;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.ImGuiFileDialog;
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
    [PluginService] internal static ICondition Condition { get; private set; } = null!;

    internal static readonly FileDialogManager FileDialogs = new();

    private static readonly string[] Commands = ["/naturalpose", "/npose"];

    private readonly Configuration config;
    private readonly PoseState state = new();
    private readonly PosingEngine engine;
    private readonly LivePoseBridge livePose = new();
    private readonly WindowSystem windows = new("NaturalPose");
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        engine = new PosingEngine(config, state, livePose);

        mainWindow = new MainWindow(config, state, livePose, () => engine.Error);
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
        PluginInterface.UiBuilder.Draw += FileDialogs.Draw;
        PluginInterface.UiBuilder.OpenMainUi += mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += mainWindow.Toggle;
        Framework.Update += OnUpdate;
    }

    private bool wasGposing;
    private bool wasLivePose;

    private void OnUpdate(IFramework framework)
    {
        var gposing = ClientState.IsGPosing;
        if (gposing && !wasGposing && config.OpenOnGpose)
            mainWindow.IsOpen = true;
        wasGposing = gposing;

        livePose.Poll();
        if (livePose.Available && !wasLivePose)
            // LivePose hooks the bone update while it starts; hook again after it so we run on top.
            Framework.RunOnTick(engine.RequestRehook, TimeSpan.FromSeconds(2));
        wasLivePose = livePose.Available;

        engine.SetMode(CurrentMode());
    }

    /// <summary>GPose, or posing yourself in the world while LivePose runs and this window is open (never in combat).</summary>
    private PoseMode CurrentMode()
    {
        if (ClientState.IsGPosing)
            return PoseMode.GPose;
        if (livePose.Available && mainWindow.IsOpen && ObjectTable.LocalPlayer != null && !InCombat)
            return PoseMode.LivePose;
        return PoseMode.None;
    }

    internal static bool InCombat => Condition[ConditionFlag.InCombat];

    public void Dispose()
    {
        Framework.Update -= OnUpdate;
        PluginInterface.UiBuilder.OpenConfigUi -= mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenMainUi -= mainWindow.Toggle;
        PluginInterface.UiBuilder.Draw -= FileDialogs.Draw;
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        foreach (var command in Commands)
            CommandManager.RemoveHandler(command);
        windows.RemoveAllWindows();
        engine.Dispose();
    }
}
