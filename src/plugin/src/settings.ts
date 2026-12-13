import {
  App,
  Notice,
  Plugin,
  PluginSettingTab,
  Setting,
  type TextComponent,
} from "obsidian";
import type { AgentDetectionResult } from "./agentDetection";
import type { SkillInstallStatusDto } from "./protocol";
import {
  BUILTIN_AGENT_PRESETS,
  DEFAULT_PARLEY_SETTINGS,
  DEFAULT_SIDE_PANEL_FONT_SIZE,
  SIDE_PANEL_FONT_SIZE_MAX,
  SIDE_PANEL_FONT_SIZE_MIN,
  clampSidePanelFontSize,
  getEnabledPresets,
  mergeParleySettings,
  parseDaemonLifecycle,
  pickDefaultPresetId,
  resolveDaemonBinaryPath,
  type DaemonLifecycle,
  type AgentPreset,
  type ParleyPluginSettings,
} from "./settingsModel";

export {
  BUILTIN_AGENT_PRESETS,
  DEFAULT_PARLEY_SETTINGS,
  DEFAULT_SIDE_PANEL_FONT_SIZE,
  SIDE_PANEL_FONT_SIZE_MAX,
  SIDE_PANEL_FONT_SIZE_MIN,
  clampSidePanelFontSize,
  getEnabledPresets,
  mergeParleySettings,
  parseDaemonLifecycle,
  pickDefaultPresetId,
  type DaemonLifecycle,
  resolveDaemonBinaryPath,
  type AgentPreset,
  type ParleyPluginSettings,
};

export interface ParleySettingsHost {
  getSettings(): ParleyPluginSettings;
  updateSettings(next: ParleyPluginSettings): Promise<void>;
  getAgentDetection(): Readonly<Record<string, AgentDetectionResult>>;
  redetectAgents(): Readonly<Record<string, AgentDetectionResult>>;
  reconnectDaemon(): Promise<void>;
  detectDaemonBinaryPath(): string;
  getSkillStatus(): Promise<SkillInstallStatusDto | null>;
  installSkills(): Promise<SkillInstallStatusDto>;
  removeSkills(): Promise<SkillInstallStatusDto>;
}

/**
 * NIT-PLG-4: commit a text setting on blur/Enter instead of every keystroke
 * (each commit reaches `saveData`, i.e. a disk write). `onCommit` receives the
 * pending raw value; it owns trimming, guards, and change detection.
 */
function bindTextCommit(
  text: TextComponent,
  initial: string,
  onCommit: (pending: string) => void | Promise<void>,
): void {
  let pending = initial;
  text.onChange((value) => {
    pending = value;
  });
  const commit = () => {
    void Promise.resolve(onCommit(pending));
  };
  text.inputEl.addEventListener("blur", commit);
  text.inputEl.addEventListener("keydown", (event) => {
    if (event.key === "Enter") {
      commit();
    }
  });
}

export class ParleySettingTab extends PluginSettingTab {
  private readonly host: ParleySettingsHost;

  constructor(app: App, plugin: Plugin, host: ParleySettingsHost) {
    super(app, plugin);
    this.host = host;
  }

  override display(): void {
    const { containerEl } = this;
    containerEl.empty();

    const detectedBinary = this.host.detectDaemonBinaryPath();

    new Setting(containerEl).setName("Parley daemon").setHeading();

    new Setting(containerEl)
      .setName("Daemon binary path")
      .setDesc(
        `Path to the 'parley' executable. Relative paths resolve against the vault root; leave blank for the default (.obsidian/plugins/parley/parley[.exe] beside the plugin). Currently resolved: ${detectedBinary}.`,
      )
      .addText((text) => {
        const configured = this.host.getSettings().daemonBinaryPath;
        text.setPlaceholder(detectedBinary).setValue(configured);
        bindTextCommit(text, configured, async (value) => {
          const trimmed = value.trim();
          const latest = this.host.getSettings();
          if (latest.daemonBinaryPath === trimmed) {
            return;
          }
          await this.host.updateSettings({
            ...latest,
            daemonBinaryPath: trimmed,
          });
        });
      })
      .addExtraButton((btn) =>
        btn
          .setIcon("rotate-ccw")
          .setTooltip("Reset to default")
          .onClick(async () => {
            await this.host.updateSettings({
              ...this.host.getSettings(),
              daemonBinaryPath: "",
            });
            new Notice(`Parley binary resolved to: ${this.host.detectDaemonBinaryPath()}`);
            this.display();
          }),
      )
      .addButton((btn) =>
        btn.setButtonText("Reconnect").onClick(async () => {
          try {
            await this.host.reconnectDaemon();
            new Notice("Connected to Parley daemon.");
          } catch (err) {
            new Notice(
              `Parley daemon connection failed: ${err instanceof Error ? err.message : String(err)}`,
            );
          }
        }),
      );

    new Setting(containerEl)
      .setName("Daemon lifecycle")
      .setDesc(
        "How the Parley daemon decides to stop itself after the Obsidian UI disconnects. Applies live; a newly spawned daemon also picks it up.",
      )
      .addDropdown((dropdown) => {
        dropdown.addOption("kill", "Kill when Obsidian closes");
        dropdown.addOption("drain", "Finish in-flight agent work, then close (default)");
        dropdown.addOption("persistent", "Keep running even when Obsidian is closed");
        dropdown.setValue(this.host.getSettings().daemonLifecycle);
        dropdown.onChange(async (value) => {
          const latest = this.host.getSettings();
          await this.host.updateSettings({
            ...latest,
            daemonLifecycle: parseDaemonLifecycle(value),
          });
        });
      });

    new Setting(containerEl)
      .setName("Auto-submit review batches")
      .setDesc(
        "Automatically press Enter after pasting a review batch handoff prompt into an agent terminal.",
      )
      .addToggle((toggle) =>
        toggle.setValue(this.host.getSettings().autoSubmitBatch).onChange(async (value) => {
          await this.host.updateSettings({
            ...this.host.getSettings(),
            autoSubmitBatch: value,
          });
        }),
      );

    const settings = this.host.getSettings();
    const detection = this.host.getAgentDetection();
    const enabledPresets = getEnabledPresets(settings.agentPresets);

    new Setting(containerEl)
      .setName("Default terminal profile")
      .setDesc("Profile spawned when opening a quick terminal tab.")
      .addDropdown((dropdown) => {
        if (enabledPresets.length > 0) {
          for (const preset of enabledPresets) {
            dropdown.addOption(preset.id, preset.label);
          }
          dropdown.setValue(
            enabledPresets.some((p) => p.id === settings.defaultPresetId)
              ? settings.defaultPresetId
              : enabledPresets[0]!.id,
          );
        } else {
          dropdown.addOption("shell", "PowerShell / Shell (fallback)");
          dropdown.setValue("shell");
          dropdown.setDisabled(true);
        }
        dropdown.onChange(async (value) => {
          const latest = this.host.getSettings();
          await this.host.updateSettings({
            ...latest,
            defaultPresetId: value,
          });
        });
      });

    new Setting(containerEl)
      .setName("Agent CLI presets")
      .setDesc("Disabled presets are hidden from the terminal and batch target menus.")
      .setHeading()
      .addButton((btn) =>
        btn.setButtonText("Re-detect").onClick(() => {
          const fresh = this.host.redetectAgents();
          const detectedCount = this.host
            .getSettings()
            .agentPresets.filter((p) => p.command !== null && fresh[p.id]?.detected).length;
          new Notice(`Detected ${detectedCount} CLI agent(s) on PATH.`);
          this.display();
        }),
      );

    for (const preset of settings.agentPresets) {
      const det = detection[preset.id];
      const isShell = preset.command === null;
      const isDetected = isShell || Boolean(det?.detected);

      const setting = new Setting(containerEl).setName(preset.label);
      if (isShell) {
        setting.setDesc("Default OS shell (always available)");
      } else if (isDetected) {
        setting.setDesc(
          det?.resolvedPath ? `Detected (${det.resolvedPath})` : "Detected on PATH",
        );
      } else if (!preset.enabled) {
        setting.setDesc("Not detected on PATH (disabled)");
      } else {
        const descFrag = document.createDocumentFragment();
        const warnSpan = document.createElement("span");
        warnSpan.className = "parley-preset-warning";
        warnSpan.textContent =
          "Warning: not detected on PATH. Launching may fail unless installed or a full path is configured.";
        descFrag.appendChild(warnSpan);
        setting.setDesc(descFrag);
      }

      if (!preset.builtIn) {
        setting.addText((text) => {
          text.setPlaceholder("Label").setValue(preset.label);
          bindTextCommit(text, preset.label, async (value) => {
            const label = value.trim();
            if (!label) {
              return;
            }
            const latest = this.host.getSettings();
            const current = latest.agentPresets.find((p) => p.id === preset.id);
            if (current?.label === label) {
              return;
            }
            await this.host.updateSettings({
              ...latest,
              agentPresets: latest.agentPresets.map((p) =>
                p.id === preset.id ? { ...p, label } : p,
              ),
            });
            this.display();
          });
        });
      }

      setting.addText((text) => {
        const initial = preset.command ?? "";
        text.setPlaceholder("Default OS shell (e.g. pwsh -NoLogo)").setValue(initial);
        bindTextCommit(text, initial, async (value) => {
          const trimmed = value.trim();
          const next = trimmed.length > 0 ? trimmed : null;
          const latest = this.host.getSettings();
          const current = latest.agentPresets.find((p) => p.id === preset.id);
          if (current?.command === next) {
            return;
          }
          await this.host.updateSettings({
            ...latest,
            agentPresets: latest.agentPresets.map((p) =>
              p.id === preset.id ? { ...p, command: next } : p,
            ),
          });
          this.display();
        });
      });

      setting.addToggle((toggle) =>
        toggle
          .setValue(preset.enabled)
          .setTooltip(preset.enabled ? "Disable integration" : "Enable integration")
          .onChange(async (value) => {
            const latest = this.host.getSettings();
            const updatedPresets = latest.agentPresets.map((p) =>
              p.id === preset.id ? { ...p, enabled: value } : p,
            );
            const currentDefault = latest.defaultPresetId;
            const defaultStillEnabled = updatedPresets.some(
              (p) => p.id === currentDefault && p.enabled,
            );
            const nextDefault = defaultStillEnabled
              ? currentDefault
              : pickDefaultPresetId(updatedPresets, this.host.getAgentDetection());

            if (value && !isDetected) {
              new Notice(
                `${preset.label} was not detected on PATH. Enabled anyway — check the command if launching fails.`,
              );
            }

            await this.host.updateSettings({
              ...latest,
              defaultPresetId: nextDefault,
              agentPresets: updatedPresets,
            });
            this.display();
          }),
      );

      if (preset.builtIn) {
        const defaultBuiltIn = BUILTIN_AGENT_PRESETS.find((b) => b.id === preset.id);
        if (defaultBuiltIn && preset.command !== defaultBuiltIn.command) {
          setting.addExtraButton((btn) =>
            btn
              .setIcon("rotate-ccw")
              .setTooltip("Reset command to built-in default")
              .onClick(async () => {
                const latest = this.host.getSettings();
                await this.host.updateSettings({
                  ...latest,
                  agentPresets: latest.agentPresets.map((p) =>
                    p.id === preset.id ? { ...defaultBuiltIn, enabled: p.enabled } : p,
                  ),
                });
                this.display();
              }),
          );
        }
      } else {
        setting.addExtraButton((btn) =>
          btn
            .setIcon("trash")
            .setTooltip("Delete custom preset")
            .onClick(async () => {
              const latest = this.host.getSettings();
              const remaining = latest.agentPresets.filter((p) => p.id !== preset.id);
              const nextDefault =
                latest.defaultPresetId === preset.id
                  ? pickDefaultPresetId(remaining, this.host.getAgentDetection())
                  : latest.defaultPresetId;
              await this.host.updateSettings({
                ...latest,
                defaultPresetId: nextDefault,
                agentPresets: remaining,
              });
              this.display();
            }),
        );
      }
    }

    let draftLabel = "";
    let draftCommand = "";
    new Setting(containerEl)
      .setName("Add custom agent preset")
      .setDesc("Define an additional CLI command profile for the '+ New Agent Tab' selector.")
      .addText((text) =>
        text.setPlaceholder("Profile name (e.g. Aider)").onChange((value) => {
          draftLabel = value.trim();
        }),
      )
      .addText((text) =>
        text.setPlaceholder("Command (e.g. aider --dark-mode)").onChange((value) => {
          draftCommand = value.trim();
        }),
      )
      .addButton((btn) =>
        btn
          .setButtonText("Add")
          .setCta()
          .onClick(async () => {
            if (!draftLabel) {
              new Notice("Enter a preset label first.");
              return;
            }
            const id = `custom_${Date.now().toString(36)}`;
            const custom: AgentPreset = {
              id,
              label: draftLabel,
              command: draftCommand.length > 0 ? draftCommand : null,
              builtIn: false,
              enabled: true,
            };
            const latest = this.host.getSettings();
            await this.host.updateSettings({
              ...latest,
              agentPresets: [...latest.agentPresets, custom],
            });
            const freshDet = this.host.getAgentDetection()[id];
            if (custom.command !== null && !freshDet?.detected) {
              new Notice(
                `${custom.label} was not detected on PATH. Added anyway — check the command if launching fails.`,
              );
            }
            this.display();
          }),
      );

    new Setting(containerEl).setName("Appearance").setHeading();

    new Setting(containerEl)
      .setName("Sidebar thread text size")
      .setDesc(
        `Font size in pixels for thread text in the Parley Threads side panel (range ${SIDE_PANEL_FONT_SIZE_MIN}–${SIDE_PANEL_FONT_SIZE_MAX}, default ${DEFAULT_SIDE_PANEL_FONT_SIZE}).`,
      )
      .addText((text) => {
        const initial = String(this.host.getSettings().sidePanelFontSize);
        text.inputEl.type = "number";
        text.inputEl.min = String(SIDE_PANEL_FONT_SIZE_MIN);
        text.inputEl.max = String(SIDE_PANEL_FONT_SIZE_MAX);
        text.inputEl.step = "1";
        text.setValue(initial);
        bindTextCommit(text, initial, async (pending) => {
          const parsed = Number.parseInt(pending.trim(), 10);
          if (!Number.isFinite(parsed)) {
            return;
          }
          const clamped = clampSidePanelFontSize(parsed);
          const latest = this.host.getSettings();
          if (latest.sidePanelFontSize === clamped) {
            return;
          }
          await this.host.updateSettings({
            ...latest,
            sidePanelFontSize: clamped,
          });
        });
      });

    new Setting(containerEl)
      .setName("Vault Agent Skill")
      .setHeading();

    const skillStatus = new Setting(containerEl)
      .setName("Installed target")
      .setDesc(
        "Installs Parley's SKILL.md into this vault's .agents/skills/parley/ folder. To use it globally across projects, copy or symlink that folder into your user skills directory manually.",
      );
    skillStatus.controlEl.createDiv({ text: "Loading...", cls: "parley-skill-status" });

    new Setting(containerEl)
      .addButton((btn) =>
        btn
          .setButtonText("Install / Update Vault Skill")
          .setCta()
          .onClick(async () => {
            try {
              await this.host.installSkills();
              new Notice("Parley vault skill installed.");
              void this.refreshSkillStatus(skillStatus);
            } catch (err) {
              new Notice(`Skill install failed: ${err instanceof Error ? err.message : String(err)}`);
            }
          }),
      )
      .addButton((btn) =>
        btn.setButtonText("Remove Vault Skill").onClick(async () => {
          try {
            await this.host.removeSkills();
            new Notice("Parley vault skill removed.");
            void this.refreshSkillStatus(skillStatus);
          } catch (err) {
            new Notice(`Skill removal failed: ${err instanceof Error ? err.message : String(err)}`);
          }
        }),
      );

    void this.refreshSkillStatus(skillStatus);
  }

  private async refreshSkillStatus(setting: Setting): Promise<void> {
    const el = setting.controlEl;
    el.empty();
    let status: SkillInstallStatusDto | null;
    try {
      status = await this.host.getSkillStatus();
    } catch (err) {
      el.createDiv({
        text: `Daemon unreachable: ${err instanceof Error ? err.message : String(err)}`,
        cls: "parley-skill-status",
      });
      return;
    }

    if (!status) {
      el.createDiv({ text: "Daemon not connected.", cls: "parley-skill-status" });
      return;
    }

    for (const target of status.targets) {
      const row = el.createDiv({ cls: `parley-skill-target is-${target.installed ? "installed" : "missing"}` });
      row.createSpan({ text: `${target.installed ? "✓" : "–"} ${target.agent}`, cls: "parley-skill-agent" });
      const detail = target.installed
        ? target.up_to_date
          ? `v${status.binary_version}`
          : `v${target.installed_version ?? "?"} (outdated)`
        : "not installed";
      row.createEl("small", { text: `${target.path} — ${detail}`, cls: "parley-skill-path" });
    }
  }
}
