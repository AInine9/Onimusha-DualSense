#!/usr/bin/env python3
"""Onimusha DualSense — Linux settings GUI (GTK4 + libadwaita).

Edits the companion's config.json, launches/stops the companion, and shows
live status from data/status.json.
"""
import json
import os
import subprocess
import sys
import threading

import gi
gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gdk, GLib, Gtk  # noqa: E402

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
# Dev tree: repo/gui/settings.py -> repo/OnimushaDualSense/bin/Release/net10.0/
# Packaged: <release>/settings.py -> <release>/ (dll in <release>/bin/)
if os.path.isfile(os.path.join(SCRIPT_DIR, "bin", "OnimushaDualSense.dll")):
    APP_ROOT = SCRIPT_DIR
    DLL = os.path.join(APP_ROOT, "bin", "OnimushaDualSense.dll")
else:
    APP_ROOT = os.path.join(os.path.dirname(SCRIPT_DIR), "OnimushaDualSense/bin/Release/net10.0")
    DLL = os.path.join(APP_ROOT, "linux-x64", "OnimushaDualSense.dll")
CONFIG = os.path.join(APP_ROOT, "config.json")
STATUS = os.path.join(APP_ROOT, "data", "status.json")

DEFAULTS = {
    "gain": 1.0,
    "adaptive_triggers": True,
    "adaptive_trigger_strength": 1.0,
    "auto_launch_game": True,
    "gauntlet_vibration": 1.0,
    "soul_vibration": 1.0,
    "rift_vibration": 1.0,
}

CUSTOM_STORE = os.path.join(os.path.dirname(CONFIG), "custom_profiles.json")
LAST_PROFILE_STORE = os.path.join(os.path.dirname(CONFIG), "last_profile.txt")

PROFILES = {
    "Custom": None,
    "Balanced (default)": None,
    "Gentle": {"gain": 0.7, "adaptive_trigger_strength": 0.7,
               "gauntlet_vibration": 0.6, "soul_vibration": 0.6, "rift_vibration": 0.6},
    "Intense": {"gain": 1.6, "adaptive_trigger_strength": 1.0,
                "gauntlet_vibration": 1.0, "soul_vibration": 1.0, "rift_vibration": 1.0},
    "Triggers only": {"gain": 0.0, "adaptive_trigger_strength": 1.0,
                      "gauntlet_vibration": 1.0, "soul_vibration": 1.0, "rift_vibration": 1.0},
    "Haptics only": {"gain": 1.0, "adaptive_trigger_strength": 0.0,
                     "gauntlet_vibration": 1.0, "soul_vibration": 1.0, "rift_vibration": 1.0},
}


def read_custom_profiles():
    data = read_json(CUSTOM_STORE, {})
    return data if isinstance(data, dict) else {}


def save_custom_profiles(profiles):
    tmp = CUSTOM_STORE + ".tmp"
    with open(tmp, "w", encoding="utf-8") as fh:
        json.dump(profiles, fh, indent=2)
        fh.write("\n")
    os.replace(tmp, CUSTOM_STORE)


def read_last_profile():
    try:
        with open(LAST_PROFILE_STORE, encoding="utf-8") as fh:
            name = fh.read().strip()
        return name or None
    except OSError:
        return None


def write_last_profile(name):
    tmp = LAST_PROFILE_STORE + ".tmp"
    with open(tmp, "w", encoding="utf-8") as fh:
        fh.write(name + "\n")
    os.replace(tmp, LAST_PROFILE_STORE)


def read_json(path, default):
    try:
        with open(path, encoding="utf-8") as fh:
            return json.load(fh)
    except (OSError, ValueError):
        return dict(default)


def write_config(values):
    cfg = read_json(CONFIG, {})
    cfg.update(values)
    tmp = CONFIG + ".tmp"
    with open(tmp, "w", encoding="utf-8") as fh:
        json.dump(cfg, fh, indent=2)
        fh.write("\n")
    os.replace(tmp, CONFIG)


def companion_pid():
    out = subprocess.run(
        ["pgrep", "-f", "dotnet.*" + DLL.split("/")[-1]],
        capture_output=True, text=True, check=False,
    )
    pids = [int(p) for p in out.stdout.split() if p.strip()]
    mine = os.getpid()
    # exclude any shell helper lines mentioning the dll name only in --help etc.
    return pids[0] if pids and pids[0] != mine else None


def run_companion_async(command, on_output=None):
    def _run():
        try:
            proc = subprocess.Popen(
                ["dotnet", DLL, command],
                cwd=REPO,
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
            )
            if on_output:
                for line in proc.stdout:
                    GLib.idle_add(on_output, line.rstrip())
            proc.wait()
        except Exception as exc:  # noqa: BLE001
            if on_output:
                GLib.idle_add(on_output, f"Error: {exc}")

    threading.Thread(target=_run, daemon=True).start()


class SettingsApp(Adw.Application):
    def __init__(self):
        super().__init__(application_id="io.github.axellageraldinc.OnimushaModSettings")
        self.sliders = {}
        self.switches = {}
        self.profile_dd = None
        self.profile_names = list(PROFILES)
        self.status_label = None
        self.launch_btn = None
        self.stop_btn = None
        self._updating = False

    # -- layout helpers -----------------------------------------------------
    @staticmethod
    def _row(label, widget, width=0, tooltip=None):
        box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        lbl = Gtk.Label(label=label, xalign=0, hexpand=True)
        if width:
            lbl.set_size_request(width, -1)
        if tooltip:
            lbl.set_tooltip_text(tooltip)
            box.append(lbl)
        box.append(widget)
        return box

    @staticmethod
    def _section(title):
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=0)
        box.set_margin_top(8)
        lbl = Gtk.Label(label=title, xalign=0)
        lbl.add_css_class("heading")
        box.append(lbl)
        return box

    def _slider_row(self, label, key, minimum, maximum, step, tooltip=None):
        scale = Gtk.Scale.new_with_range(Gtk.Orientation.HORIZONTAL, minimum, maximum, step)
        scale.set_hexpand(True)
        scale.set_draw_value(True)
        scale.set_value(1.0)
        scale.connect("value-changed", self._on_slider, key)
        self.sliders[key] = scale
        return self._row(label, scale, 210, tooltip)

    def _switch_row(self, label, key, tooltip=None):
        sw = Gtk.Switch()
        sw.set_active(True)
        sw.connect("state-set", self._on_switch, key)
        self.switches[key] = sw
        return self._row(label, sw, 0, tooltip)

    # -- config plumbing ----------------------------------------------------
    def _on_slider(self, scale, key):
        if self._updating:
            return
        write_config({key: round(scale.get_value(), 3)})
        self._mark_custom()

    def _on_switch(self, sw, state, key):
        write_config({key: bool(state)})
        self._mark_custom()
        return False  # let GTK apply the new state

    def _mark_custom(self):
        if self.profile_dd is not None:
            self.profile_dd.set_selected(0)
        write_last_profile("Custom")

    def _rebuild_profile_dropdown(self, select_name=None):
        if self.profile_dd is None:
            return
        self.profile_names = list(PROFILES) + sorted(read_custom_profiles())
        self.profile_dd.set_model(Gtk.StringList.new(self.profile_names))
        if select_name and select_name in self.profile_names:
            idx = self.profile_names.index(select_name)
        else:
            idx = 0
        self._updating = True
        self.profile_dd.set_selected(idx)
        self._updating = False

    def _selected_profile_name(self):
        if self.profile_dd is None:
            return "Custom"
        idx = self.profile_dd.get_selected()
        names = self.profile_names
        return names[idx] if 0 <= idx < len(names) else "Custom"

    def _save_custom_profile(self, _btn):
        # GTK4 removed Gtk.Dialog.run(); present() + response callback instead.
        dialog = Gtk.Dialog(title="Save profile as…", transient_for=self.get_active_window())
        dialog.add_buttons("Cancel", Gtk.ResponseType.CANCEL, "Save", Gtk.ResponseType.OK)
        entry = Gtk.Entry(text=self._selected_profile_name() if self._selected_profile_name() != "Custom" else "My profile")
        entry.set_margin_top(12)
        entry.set_margin_bottom(12)
        entry.set_margin_start(12)
        entry.set_margin_end(12)
        dialog.get_content_area().append(entry)
        dialog.set_default_response(Gtk.ResponseType.OK)

        def on_response(dlg, response):
            dlg.destroy()
            if response != Gtk.ResponseType.OK:
                return
            name = entry.get_text().strip()
            if not name:
                return
            values = {k: round(float(v.get_value()), 3) for k, v in self.sliders.items()}
            values.update({k: bool(v.get_state()) for k, v in self.switches.items()})
            profiles = read_custom_profiles()
            profiles[name] = values
            save_custom_profiles(profiles)
            self._rebuild_profile_dropdown(name)
            write_last_profile(name)
            if self.status_label:
                self.status_label.set_text(f"Saved profile '{name}'.")

        dialog.connect("response", on_response)
        dialog.present()
        entry.grab_focus()

    def _delete_custom_profile(self, _btn):
        name = self._selected_profile_name()
        profiles = read_custom_profiles()
        if name not in profiles:
            if self.status_label:
                self.status_label.set_text("Select one of your saved profiles to delete.")
            return
        del profiles[name]
        save_custom_profiles(profiles)
        self._rebuild_profile_dropdown("Custom")
        write_last_profile("Custom")
        if self.status_label:
            self.status_label.set_text(f"Deleted profile '{name}'.")

    def _restore_last_profile(self):
        """Called at startup: rebuild dropdown and reselect the last-used profile."""
        self._rebuild_profile_dropdown(read_last_profile())

    def _load_config(self):
        cfg = read_json(CONFIG, {})
        self._updating = True
        try:
            for key, scale in self.sliders.items():
                scale.set_value(float(cfg.get(key, DEFAULTS.get(key, 1.0))))
            for key, sw in self.switches.items():
                sw.set_state(bool(cfg.get(key, DEFAULTS.get(key, True))))
        finally:
            self._updating = False
        self._detect_profile(cfg)

    def _detect_profile(self, cfg):
        def g(name):
            return float(cfg.get(name, DEFAULTS[name]))

        def b(name):
            return bool(cfg.get(name, DEFAULTS[name]))

        idx = 0
        if (g("gain") == 1 and g("adaptive_trigger_strength") == 1
                and g("gauntlet_vibration") == 1 and g("soul_vibration") == 1
                and g("rift_vibration") == 1 and b("adaptive_triggers")):
            idx = 1
        elif g("gain") == 0 and g("adaptive_trigger_strength") == 1 and b("adaptive_triggers"):
            idx = 4
        elif g("adaptive_trigger_strength") == 0 or not b("adaptive_triggers"):
            idx = 5
        elif g("gain") > 1:
            idx = 3
        elif g("gain") < 1:
            idx = 2
        if self.profile_dd is None:
            return
        last = read_last_profile()
        name = None
        if last in read_custom_profiles() or (last in PROFILES and last not in (None, "Custom")):
            name = last
        elif idx > 0:
            name = list(PROFILES)[idx]
        if name is None:
            name = "Custom" if idx == 0 else list(PROFILES)[idx]
        self._rebuild_profile_dropdown(name)

    def _apply_profile(self, _dd, _param):
        if self._updating:
            return
        name = self._selected_profile_name()
        write_last_profile(name)
        if name == "Custom":
            return
        if name == "Balanced (default)":
            self._reset_defaults()
            return
        values = PROFILES.get(name) or read_custom_profiles().get(name)
        if values:
            self._updating = True  # selection persists; don't bounce to Custom
            write_config(values)
            self._load_config()
            self._updating = False

    def _reset_defaults(self):
        cfg = read_json(CONFIG, {})
        cfg.update(DEFAULTS)
        write_config(DEFAULTS)
        self._load_config()
        if self.status_label:
            self.status_label.set_text("Restored defaults (gain 1.0, all effects on at full strength).")

    # -- companion control --------------------------------------------------
    def _refresh_status(self):
        if self.status_label is None:
            return True
        running = companion_pid() is not None
        if running:
            detail = ""
            st = read_json(STATUS, {})
            if st.get("running"):
                latency = st.get("output_latency_ms", 0) or 0
                plays_obj = st.get("extended_plays") or {}
                plays = sum(v for v in plays_obj.values() if isinstance(v, (int, float)))
                detail = f"  ·  {int(plays)} haptic events played  ·  {latency:.0f} ms latency"
            text = "Companion running" + detail
        else:
            text = "Companion not running — press Launch to start"
        if self.status_label.get_text() != text:
            self.status_label.set_text(text)
        if self.launch_btn is not None:
            self.launch_btn.set_sensitive(not running)
        if self.stop_btn is not None:
            self.stop_btn.set_sensitive(running)
        return True

    def _reload_from_disk(self):
        try:
            cfg = read_json(CONFIG, {})
            self._updating = True
            for key, scale in self.sliders.items():
                want = float(cfg.get(key, DEFAULTS.get(key, 1.0)))
                if abs(scale.get_value() - want) > 0.001:
                    scale.set_value(want)
            for key, sw in self.switches.items():
                want = bool(cfg.get(key, DEFAULTS.get(key, True)))
                if sw.get_state() != want:
                    sw.set_state(want)
        except Exception:  # noqa: BLE001 - config mid-write
            pass
        finally:
            self._updating = False
        return True

    def _on_launch(self, _btn):
        if companion_pid() is not None:
            return
        run_companion_async("launch")

    def _on_stop(self, _btn):
        run_companion_async("stop")

    def _on_diagnose(self, _btn, window):
        def _done(out):
            dlg = Adw.MessageDialog(
                heading="Diagnostics",
                body=out.strip() or "(no output)",
                close_response="close",
            )
            dlg.add_response("close", "Close")
            dlg.set_transient_for(window)
            dlg.present()

        def _run():
            try:
                proc = subprocess.run(
                    ["dotnet", DLL, "diagnose"],
                    cwd=REPO, capture_output=True, text=True, timeout=30,
                )
                out = (proc.stdout or "") + (proc.stderr or "")
            except Exception as exc:  # noqa: BLE001
                out = f"Diagnostics failed: {exc}"
            GLib.idle_add(_done, out)

        threading.Thread(target=_run, daemon=True).start()

    # -- activation ---------------------------------------------------------
    def do_activate(self):
        win = self.get_active_window()
        if win is None:
            win = Adw.ApplicationWindow(application=self, title="Onimusha DualSense Settings")
            win.set_default_size(480, 620)

            css = Gtk.CssProvider()
            css.load_from_string(".danger { background: #c0392b; color: white; }")
            display = Gdk.Display.get_default()
            if display is not None:
                Gtk.StyleContext.add_provider_for_display(display, css, Gtk.STYLE_PROVIDER_PRIORITY_USER)

            header = Adw.HeaderBar()
            banner = Gtk.Label(label="Onimusha DualSense — Linux settings")
            banner.add_css_class("title-2")
            banner.set_margin_top(12)
            banner.set_margin_bottom(4)
            subtitle = Gtk.Label(
                label="Edits config.json. The companion reads it at launch — changes apply next time you start the mod.",
            )
            subtitle.add_css_class("dim-label")
            subtitle.set_wrap(True)
            subtitle.set_margin_bottom(8)

            self.profile_dd = Gtk.DropDown.new_from_strings(list(PROFILES))
            self.profile_dd.connect("notify::selected", self._apply_profile)
            profile_row = self._row("Profile", self.profile_dd)
            save_profile_btn = Gtk.Button(label="Save profile as…")
            save_profile_btn.connect("clicked", self._save_custom_profile)
            del_profile_btn = Gtk.Button(label="Delete profile")
            del_profile_btn.connect("clicked", self._delete_custom_profile)
            profile_box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
            profile_box.append(profile_row)
            profile_box.append(save_profile_btn)
            profile_box.append(del_profile_btn)

            gain = self._slider_row(
                "Haptic volume (gain)", "gain", 0, 3, 0.05,
                "Overall strength of all sound-based haptic feedback (footsteps, hits, UI).\n"
                "0 = silent, 1 = as generated from the game's sounds, up to 3 = three times stronger.")
            trigger_strength = self._slider_row(
                "R2/L2 resistance (game profiles)", "adaptive_trigger_strength", 0, 1, 0.05,
                "Scales the game's own adaptive-trigger resistance curves on both triggers\n"
                "(bow draw, aiming, defense). 0 = triggers stay loose, 1 = full game resistance.")
            gauntlet = self._slider_row(
                "Gauntlet hum (L2)", "gauntlet_vibration", 0, 1, 0.05,
                "Faint continuous vibration in L2 while the gauntlet is drawing.\n"
                "Only felt while the trigger is held.")
            soul = self._slider_row(
                "Soul pulse (L2)", "soul_vibration", 0, 1, 0.05,
                "Pulse in L2 when absorbing a soul.")
            rift = self._slider_row(
                "Rift vibration (L2)", "rift_vibration", 0, 1, 0.05,
                "Grinding vibration in L2 while sealing a rift.\n"
                "Replaces the resistance curve on L2 during the seal; set 0 to keep plain resistance.")
            adaptive = self._switch_row(
                "Adaptive triggers", "adaptive_triggers",
                "Master switch for all trigger effects. When off, triggers behave like a normal controller.")
            auto_launch = self._switch_row(
                "Auto-launch game with the mod", "auto_launch_game",
                "When launching the mod, start Onimusha through Steam automatically.\n"
                "Turn off to start the game yourself after pressing Launch.")

            self.launch_btn = Gtk.Button(label="Launch mod + game")
            self.launch_btn.add_css_class("suggested-action")
            self.launch_btn.set_size_request(-1, 40)
            self.launch_btn.connect("clicked", self._on_launch)
            self.stop_btn = Gtk.Button(label="Stop mod")
            self.stop_btn.add_css_class("danger")
            self.stop_btn.set_size_request(-1, 40)
            self.stop_btn.connect("clicked", self._on_stop)
            reset_btn = Gtk.Button(label="Reset all to defaults")
            reset_btn.connect("clicked", lambda _b: self._reset_defaults())
            diag_btn = Gtk.Button(label="Diagnose")
            diag_btn.connect("clicked", self._on_diagnose, win)

            self.status_label = Gtk.Label(label="Checking companion…", wrap=True)
            self.status_label.add_css_class("dim-label")
            self.status_label.set_margin_top(8)

            content = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=10)
            content.set_margin_top(12)
            content.set_margin_bottom(12)
            content.set_margin_start(16)
            content.set_margin_end(16)
            for widget in (
                banner, subtitle, profile_box,
                self._section("Haptics"), gain,
                self._section("Trigger effects (R2 resistance + L2 vibrations)"),
                trigger_strength, gauntlet, soul, rift,
                adaptive, auto_launch,
                self._section("Control"),
                self.launch_btn, self.stop_btn, reset_btn, diag_btn,
                self.status_label,
            ):
                content.append(widget)

            scrolled = Gtk.ScrolledWindow(hexpand=True, vexpand=True)
            scrolled.set_child(content)
            root = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=0)
            root.append(header)
            root.append(scrolled)
            win.set_content(root)

        win.present()
        self._load_config()  # restores last-used profile via _detect_profile
        self._refresh_status()
        GLib.timeout_add(2000, self._refresh_status)
        GLib.timeout_add(1500, self._reload_from_disk)


def main():
    app = SettingsApp()
    return app.run(sys.argv)


if __name__ == "__main__":
    raise SystemExit(main())
