using System;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Windowing;

using UpscaleBuddy.FrameGeneration;
using UpscaleBuddy.Game;

namespace UpscaleBuddy.Windows;

public class ConfigWindow(UpscaleBuddyConfiguration configuration, DlssPath dlssPath, FramePacer framePacer, UiLayer uiLayer,
	FrameGenerationRunner frameGeneration, ClipboardGuard clipboardGuard, EffectMask effectMask, ReShadeEffects reShade)
	: Window("UpscaleBuddy", ImGuiWindowFlags.AlwaysAutoResize)
{
	// The configuration saves the enum value. The list order is independent of it.
	private static readonly UpscaleMode[] Modes =
	[
		UpscaleMode.Off, UpscaleMode.NativeAa, UpscaleMode.Quality, UpscaleMode.Balanced, UpscaleMode.Performance,
		UpscaleMode.UltraPerformance, UpscaleMode.Supersample125, UpscaleMode.Supersample15, UpscaleMode.Supersample175,
		UpscaleMode.Supersample20,
	];

	private static readonly string[] ModeNames =
	[
		"Off (the game's own upscaler)", "Native AA (100% resolution)", "Quality (67% resolution)", "Balanced (59% resolution)",
		"Performance (50% resolution)", "Ultra Performance (33% resolution)", "Supersample 125% (experimental)",
		"Supersample 150% (experimental)", "Supersample 175% (experimental)", "Supersample 200% (experimental)",
	];
	private static readonly UpscaleMode[] NativeModes =
	[
		UpscaleMode.Off, UpscaleMode.GameSettings, UpscaleMode.NativeAa, UpscaleMode.Quality, UpscaleMode.Balanced,
		UpscaleMode.Performance, UpscaleMode.UltraPerformance,
	];
	private static readonly string[] NativeModeNames =
	[
		"Off (game only)", "Game settings", "Native AA (DLAA)", "Quality", "Balanced", "Performance", "Ultra Performance",
	];

	private static readonly Upscaler[] Upscalers = [Upscaler.BuiltInFsr3, Upscaler.AmdFsr, Upscaler.IntelXess];

	private static readonly string[] UpscalerNames =
	[
		"FSR 3.1 (built in, any GPU)", "AMD FSR (FSR 4 on supported AMD GPUs)", "Intel XeSS",
	];

	// Only on an NVIDIA GPU the game finds DLSS capable
	private static readonly Upscaler[] UpscalersWithDlss = [.. Upscalers, Upscaler.NvidiaDlss];
	private static readonly string[] UpscalerNamesWithDlss = [.. UpscalerNames, "NVIDIA DLSS / DLAA (the game's own)"];

	private static readonly DlssPreset[] Presets = [DlssPreset.Default, DlssPreset.K, DlssPreset.J, DlssPreset.L, DlssPreset.M];
	private static readonly string[] PresetNames = ["Default", "K", "J", "L", "M"];

	public override void Draw()
	{
		ImGui.BeginDisabled(!dlssPath.Available);

		Upscaler[] upscalers = dlssPath.NativeDlssSupported ? UpscalersWithDlss : Upscalers;
		string[] upscalerNames = dlssPath.NativeDlssSupported ? UpscalerNamesWithDlss : UpscalerNames;
		int upscaler = Array.IndexOf(upscalers, configuration.Upscaler);
		if (ImGui.Combo("Upscaler", ref upscaler, upscalerNames, upscalerNames.Length))
		{
			configuration.Upscaler = upscalers[upscaler];
			configuration.Save();
		}

		bool nvidia = configuration.Upscaler == Upscaler.NvidiaDlss;
		UpscaleMode[] modes = nvidia ? NativeModes : Modes;
		string[] modeNames = nvidia ? NativeModeNames : ModeNames;
		int mode = Array.IndexOf(modes, nvidia ? configuration.EffectiveNativeDlssMode : configuration.Mode);
		if (nvidia && mode < 0)
			mode = 1;
		if (ImGui.Combo("Mode", ref mode, modeNames, modeNames.Length))
		{
			if (nvidia)
				configuration.NativeDlssMode = modes[mode];
			else
				configuration.Mode = modes[mode];
			configuration.Save();
		}
		if (nvidia && ImGui.IsItemHovered())
			ImGui.SetTooltip("DLSS quality presets use a fixed render size. Game settings keeps the game's dynamic scaling.");

		if (nvidia)
		{
			int preset = Array.IndexOf(Presets, configuration.DlssPreset);
			if (ImGui.Combo("DLSS preset", ref preset, PresetNames, PresetNames.Length))
			{
				configuration.DlssPreset = Presets[preset];
				configuration.Save();
			}

			if (ImGui.IsItemHovered())
			{
				ImGui.SetTooltip(
					"The DLSS model for every quality mode and DLAA.\n" +
					"Default: NVIDIA's choice for each mode. K: best image quality, the highest cost.\n" +
					"J: like K, with less ghosting and more flicker. L and M: NVIDIA's choice for Ultra Performance and Performance.\n" +
					"An NVIDIA app override for the game takes priority.");
			}
		}
		ImGui.BeginDisabled(configuration.Upscaler == Upscaler.IntelXess || nvidia);
		if (ImGui.Checkbox("Sharpening (FSR only)", ref configuration.Sharpening))
			configuration.Save();

		ImGui.BeginDisabled(!configuration.Sharpening);
		if (ImGui.SliderFloat("Sharpness", ref configuration.Sharpness, 0.0f, 1.0f))
			configuration.Save();
		ImGui.EndDisabled();
		ImGui.EndDisabled();

		ImGui.BeginDisabled(!effectMask.Available);
		if (ImGui.SliderFloat("Rain and effects clarity", ref configuration.EffectResponsiveness, 0.0f, 10.0f, "%.1f"))
			configuration.Save();
		ImGui.EndDisabled();
		if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
		{
			ImGui.SetTooltip(
				"Keeps rain and spell effects clear. Without it, the upscaler can smear them across frames.\n" +
				"Higher values keep more of them. 0 turns this off.\n" +
				"FSR 3.1, XeSS and DLSS use this setting. FSR 4 ignores it.");
		}

		if (ImGui.Checkbox("Show timings", ref configuration.ShowTimings))
			configuration.Save();

#if DEBUG
		// An A/B test. It checks whether shared targets cost the game's passes more than the copies.
		// See UpscaleBuddyConfiguration.ZeroCopy.
		ImGui.BeginDisabled(configuration.Upscaler == Upscaler.BuiltInFsr3);
		if (ImGui.Checkbox("Zero copy (shared render targets)", ref configuration.ZeroCopy))
			configuration.Save();
		ImGui.EndDisabled();
#endif

		ImGui.EndDisabled();

		ImGui.TextDisabled(nvidia ? "Set 3D Resolution Scaling in the game to NVIDIA DLSS." :
			"Set 3D Resolution Scaling in the game to AMD FSR.");
		ImGui.TextDisabled(dlssPath.Status);
		if (dlssPath.Running)
		{
			ImGui.TextDisabled(
				$"The game renders at {dlssPath.RenderWidth}x{dlssPath.RenderHeight}. You see {dlssPath.OutputWidth}x{dlssPath.OutputHeight}.");
			if (configuration.ShowTimings)
				ImGui.TextDisabled($"Upscaler per frame: CPU {dlssPath.CpuMs:F3} ms, {dlssPath.GpuTimings}");
		}

		ImGui.Separator();
		ImGui.BeginDisabled(!clipboardGuard.Available);
		if (ImGui.Checkbox("Prevent freezes when copying (clipboard fix)", ref configuration.SkipClipboardRead))
			configuration.Save();
		if (ImGui.IsItemHovered())
		{
			ImGui.SetTooltip(
				"Stops the game from freezing for a couple of seconds when you copy something in another program.");
		}

		ImGui.EndDisabled();

		if (reShade.Available)
		{
			ImGui.BeginDisabled(!uiLayer.Available);
			if (ImGui.Checkbox("ReShade effects under the UI", ref configuration.ReShadeBeforeUi))
				configuration.Save();
			if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
			{
				ImGui.SetTooltip(
					"ReShade changes only the game world. The UI and nameplates keep their normal look.\n" +
					"The game's brightness setting also applies to ReShade's effects.\n" +
					"With frame generation, ReShade runs once for each rendered frame, not for each shown frame.");
			}

			ImGui.EndDisabled();
		}

		ImGui.BeginDisabled(!framePacer.Available);
		if (ImGui.Checkbox("Low latency frame limiter", ref configuration.LowLatencyLimiter))
			configuration.Save();
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("Replaces the game's 60 and 30 fps limits. Your input reaches the screen sooner at the same frame rate.");
		ImGui.EndDisabled();

		ImGui.BeginDisabled(!framePacer.Available || !uiLayer.Available);
		if (dlssPath.NvidiaAdapter || configuration.FrameGenerator == FrameGenerator.Dlss)
		{
			ImGui.BeginDisabled(configuration.FrameGeneration);
			int generator = (int)configuration.FrameGenerator;
			if (ImGui.Combo("Frame generator", ref generator, "AMD FSR\0NVIDIA DLSS (experimental)\0"))
			{
				configuration.FrameGenerator = (FrameGenerator)generator;
				configuration.Save();
			}

			if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
				ImGui.SetTooltip("Turn off frame generation to switch.\nDLSS presents on the game thread and falls back to FSR if unavailable.");
			ImGui.EndDisabled();
		}
#if DEBUG
		bool forceGameThread = dlssPath.NvidiaAdapter && configuration.FrameGenerator == FrameGenerator.Dlss;
		ImGui.BeginDisabled(configuration.FrameGeneration || forceGameThread);
		int queue = (int)(forceGameThread ? FrameGenerationQueue.GameThread : configuration.FrameGenerationQueue);
		if (ImGui.Combo("Frame generation mode", ref queue, "Auto\0Synchronous (threaded)\0Compute (threaded)\0Game thread\0"))
		{
			configuration.FrameGenerationQueue = (FrameGenerationQueue)queue;
			configuration.Save();
		}

		if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
		{
			ImGui.SetTooltip(
				"Auto presents both frames on the game thread on NVIDIA. This can lower the maximum frame rate.\n" +
				"Threaded modes use a separate presenter when available and may crash on NVIDIA.\n" +
				"Turn off frame generation to change modes.");
		}

		ImGui.EndDisabled();
#endif
		if (ImGui.Checkbox("Frame generation", ref configuration.FrameGeneration))
			configuration.Save();
		if (ImGui.IsItemHovered())
		{
			ImGui.SetTooltip(
				"Adds frames between pairs of real frames. The default is 2x.\n" +
				"The game's Frame Rate Threshold setting has no effect while this is on.\n" +
				"Needs the upscaler above to be on. Also limits the frame rate like the low latency frame limiter.");
		}

		ImGui.EndDisabled();
		if (!configuration.FrameGeneration)
			return;

		int refresh = framePacer.RefreshRate;
		if (refresh >= 60)
		{
			// A stored 0 means the refresh rate. Thus a different display keeps "refresh rate".
			int target = configuration.FrameGenerationTarget is > 0 and var set && set < refresh ? set : refresh;
			if (ImGui.SliderInt("Target", ref target, 60, refresh, target == refresh ? "%d fps (refresh rate)" : "%d fps"))
			{
				configuration.FrameGenerationTarget = target >= refresh ? 0 : target;
				configuration.Save();
			}

			if (ImGui.IsItemHovered())
			{
				ImGui.SetTooltip(
					"Target display rate including generated frames.\n" +
					"A target that does not divide evenly into the refresh rate needs a variable refresh rate display\n" +
					"(G-Sync or FreeSync).");
			}

			if (dlssPath.NvidiaAdapter && configuration.FrameGenerator == FrameGenerator.Dlss)
				this.DrawDynamicGeneration(target);
		}

		if (ImGui.Checkbox("Vsync", ref configuration.FrameGenerationVsync))
			configuration.Save();
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("On: no tearing. Off: frames can appear a little sooner, but you can see tearing.");

		// Each real frame waits half a rendered frame behind the generated one, plus about 1 ms of generation
		int rendered = framePacer.GenerationRate;
		if (frameGeneration.Dynamic)
		{
			if (framePacer.RenderedFps > 0 && !frameGeneration.Paused)
				ImGui.TextDisabled($"Game rendering at {framePacer.RenderedFps:F0} fps");
		}
		else if (rendered > 0)
		{
			ImGui.TextDisabled(
				$"The game renders {rendered} fps and you see {rendered * 2} fps. Input delay increases by about {(500 / rendered) + 1} ms.");
		}

		if (!framePacer.KeepingUp && !frameGeneration.Dynamic)
		{
			int sustained = framePacer.SustainedTarget;
			ImGui.TextColored(ImGuiColors.DalamudOrange, sustained >= 60
				? $"Too slow for this target. This scene holds about {sustained} fps. Lower the target."
				: "The game is too slow here for frame generation.");
		}

		if (framePacer.DalamudInPresent1)
		{
			ImGui.TextColored(ImGuiColors.DalamudOrange,
				"Dalamud's ReShade setting makes frame generation slower. Frame generation still works, but you may need a lower target.\n" +
				"To fix this, open Dalamud Settings > Experimental and set \"ReShade handling mode\" to \"Default\".\n" +
				"Then restart the game.");
		}

		ImGui.TextWrapped(frameGeneration.Paused
			? "Paused while you are AFK or the game window is in the background."
			: frameGeneration.Status);
		if (!frameGeneration.Paused && frameGeneration.SynchronousReason is { } reason)
			ImGui.TextDisabled($"Synchronous: {reason}");
		if (configuration.ShowTimings && frameGeneration.Async)
			ImGui.TextDisabled($"Generation and finish on the D3D12 compute queue: {frameGeneration.AsyncQueueMs:F3} ms");
	}

	private void DrawDynamicGeneration(int target)
	{
		int supported = frameGeneration.SupportedMultiplier;
		ImGui.BeginDisabled(supported == 2);
		if (ImGui.Checkbox("Dynamic multi-frame generation", ref configuration.DynamicDlss))
			configuration.Save();
		ImGui.EndDisabled();
		if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
			ImGui.SetTooltip("Starts at 2x. Increases after 2 seconds under load and decreases after 5 seconds of recovery.");
		if (supported == 2)
		{
			ImGui.TextDisabled("Only 2x is available this session.");
			return;
		}

		if (!configuration.DynamicDlss || supported < 3)
			return;

		int maximum = Math.Clamp(configuration.MaxMultiplier, 2, supported);
		if (ImGui.SliderInt("Maximum multiplier", ref maximum, 2, supported, "%dx"))
		{
			configuration.MaxMultiplier = maximum;
			configuration.Save();
		}

		int highest = Math.Min(120, target / 2);
		int minimum = Math.Clamp(configuration.MinRenderedFps, 20, highest);
		if (ImGui.SliderInt("Minimum rendered FPS", ref minimum, 20, highest, "%d fps"))
		{
			configuration.MinRenderedFps = minimum;
			configuration.Save();
		}
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("Limits the multiplier to keep input responsive. Actual game FPS can still drop below this.");

		int limit = DynamicMultiplier.Limit(target, minimum, maximum, supported);
		ImGui.TextDisabled($"Up to {limit}x at {target} fps with this minimum.");
	}
}
