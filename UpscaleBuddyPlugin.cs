using System;
using System.Threading;

using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

using UpscaleBuddy.Game;
using UpscaleBuddy.Windows;

namespace UpscaleBuddy;

public class UpscaleBuddyPlugin: IDalamudPlugin
{
	private const string CommandName = "/upscalebuddy";

	private readonly UpscaleBuddyConfiguration configuration;
	private readonly DlssPath dlssPath;
	private readonly FrameGenerationRunner frameGeneration;
	private readonly UiLayer uiLayer;
	private readonly FramePacer framePacer;
	private readonly ClipboardGuard clipboardGuard;
	private readonly EffectMask effectMask;
	private readonly ReShadeEffects reShade;
	private readonly WindowSystem windowSystem;
	private readonly ConfigWindow configWindow;

	public UpscaleBuddyPlugin(IDalamudPluginInterface pluginInterface)
	{
		pluginInterface.Create<Service>();

		this.configuration = Service.PluginInterface.GetPluginConfig() as UpscaleBuddyConfiguration ??
		                     new UpscaleBuddyConfiguration();

		this.effectMask = new EffectMask();
		this.reShade = new ReShadeEffects(this.configuration);
		this.dlssPath = new DlssPath(this.configuration, this.effectMask, this.reShade.Depth);
		this.frameGeneration = new FrameGenerationRunner(this.configuration, this.dlssPath);
		this.uiLayer = new UiLayer(this.configuration, this.frameGeneration, this.reShade);
		this.framePacer = new FramePacer(this.configuration, this.uiLayer, this.frameGeneration, this.reShade);
		this.clipboardGuard = new ClipboardGuard(this.configuration);

		this.windowSystem = new WindowSystem("UpscaleBuddy");
		this.configWindow = new ConfigWindow(this.configuration, this.dlssPath, this.framePacer, this.uiLayer, this.frameGeneration,
			this.clipboardGuard, this.effectMask, this.reShade);
		this.windowSystem.AddWindow(this.configWindow);

		Service.PluginInterface.UiBuilder.Draw += this.windowSystem.Draw;
		Service.PluginInterface.UiBuilder.OpenConfigUi += this.configWindow.Toggle;
		Service.CommandManager.AddHandler(
			CommandName,
			new CommandInfo((_, _) => this.configWindow.Toggle()) { HelpMessage = "Open the UpscaleBuddy settings." });
		Service.Framework.Update += this.OnFrameworkUpdate;
	}

	private void OnFrameworkUpdate(IFramework framework)
	{
		this.dlssPath.Update();
#if DEBUG
		if (PerfLog.Report(typeof(UpscaleBuddyPlugin).Assembly.GetName().Version, this.dlssPath.Status, this.frameGeneration.Status) is { } line)
			Service.PluginLog.Information(line);
#endif
	}

	protected virtual void Dispose(bool disposing)
	{
		if (!disposing)
		{
			return;
		}

		this.clipboardGuard.Dispose();
		Service.Framework.Update -= this.OnFrameworkUpdate;
		Service.CommandManager.RemoveHandler(CommandName);
		Service.PluginInterface.UiBuilder.Draw -= this.windowSystem.Draw;
		Service.PluginInterface.UiBuilder.OpenConfigUi -= this.configWindow.Toggle;
		this.windowSystem.RemoveAllWindows();

		// Present and the tick wait run on the framework thread
		this.framePacer.StopPresenter();
		Service.Framework.RunOnFrameworkThread(this.framePacer.Dispose).Wait();

		// Give queued render commands (upscaler, UI composite) time to finish before the teardown.
		Service.Framework.RunOnFrameworkThread(() =>
		{
			this.dlssPath.Stop();
			this.uiLayer.Stop();
			this.effectMask.Stop();
			this.reShade.Depth.Stop();
		}).Wait();
		Thread.Sleep(200);
		Service.Framework.RunOnFrameworkThread(() =>
		{
			this.dlssPath.Finish();
			this.uiLayer.Dispose();
			this.frameGeneration.Dispose();
			this.reShade.Dispose();
		}).Wait();
		this.dlssPath.Dispose();
		Service.Framework.RunOnFrameworkThread(this.effectMask.Dispose).Wait();
	}

	public void Dispose()
	{
		this.Dispose(true);
		GC.SuppressFinalize(this);
	}
}
