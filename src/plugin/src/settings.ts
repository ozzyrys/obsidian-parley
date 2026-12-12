import {
  App,
  Notice,
  Plugin,
  PluginSettingTab,
  Setting,
  type TextComponent,
} from "obsidian";
import type { SkillInstallStatusDto } from "./protocol";
import {
  BUILTIN_AGENT_PRESETS,
  DEFAULT_PARLEY_SETTINGS,
  mergeParleySettings,
  resolveDaemonBinaryPath,
  type AgentPreset,
  type ParleyPluginSettings,
} from "./settingsModel";

export {
  BUILTIN_AGENT_PRESETS,
  DEFAULT_PARLEY_SETTINGS,
  mergeParleySettings,
  resolveDaemonBinaryPath,
  type AgentPreset,
  type ParleyPluginSettings,
};

export interface ParleySettingsHost {
  getSettings(): ParleyPluginSettings;
  updateSettings(next: ParleyPluginSettings): Promise<void>;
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

    new Setting(containerEl)
      .setName("Default terminal profile")
      .setDesc("Profile spawned when opening a quick terminal tab.")
      .addDropdown((dropdown) => {
        for (const preset of this.host.getSettings().agentPresets) {
          dropdown.addOption(preset.id, preset.label);
        }
        dropdown.setValue(this.host.getSettings().defaultPresetId);
        dropdown.onChange(async (value) => {
          await this.host.updateSettings({
            ...this.host.getSettings(),
            defaultPresetId: value,
          });
        });
      });

    new Setting(containerEl).setName("Agent CLI presets").setHeading();

    for (const preset of this.host.getSettings().agentPresets) {
      const setting = new Setting(containerEl).setName(preset.label).setDesc(
        preset.builtIn
          ? `Built-in preset (${preset.command ?? "default OS shell"})`
          : "Custom CLI preset",
      );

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
        });
      });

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
                    p.id === preset.id ? defaultBuiltIn : p,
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
                  ? "shell"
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
            };
            const latest = this.host.getSettings();
            await this.host.updateSettings({
              ...latest,
              agentPresets: [...latest.agentPresets, custom],
            });
            this.display();
          }),
      );

    new Setting(containerEl)
      .setName("Global Agent Skills")
      .setHeading();

    const skillStatus = new Setting(containerEl)
      .setName("Installed targets")
      .setDesc(
        "Installs the Parley SKILL.md into agent skill directories so external CLIs can drive this daemon.",
      );
    skillStatus.controlEl.createDiv({ text: "Loading...", cls: "parley-skill-status" });

    new Setting(containerEl)
      .addButton((btn) =>
        btn
          .setButtonText("Install / Update Global Skills")
          .setCta()
          .onClick(async () => {
            try {
              await this.host.installSkills();
              new Notice("Parley global skills installed.");
              void this.refreshSkillStatus(skillStatus);
            } catch (err) {
              new Notice(`Skill install failed: ${err instanceof Error ? err.message : String(err)}`);
            }
          }),
      )
      .addButton((btn) =>
        btn.setButtonText("Remove Global Skills").onClick(async () => {
          try {
            await this.host.removeSkills();
            new Notice("Parley global skills removed.");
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
