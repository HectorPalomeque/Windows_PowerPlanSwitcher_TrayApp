# Switch Power Plan

Switch Windows power plans from the notification area. Set up a one-click cycle for working at your desk, going mobile, or saving battery. Edit what each plan does on AC and battery, or keep the PC awake for a task **without switching plans**.

**[Download 2.1.0 for Windows (.zip)](https://github.com/HectorPalomeque/Windows_PowerPlanSwitcher_TrayApp/releases/download/v2.1.0/SwitchPowerPlan-2.1.0-Windows.zip)** · [What's new](RELEASE-NOTES.md) · [MIT license](LICENSE)

## Get started

1. Extract the ZIP, move `SwitchPowerTray.exe` to a permanent folder, and run it. No traditional installer is required.
2. Find the icon in the Windows notification area. It may be under the **^** arrow.
3. **Left-click** to cycle through your selected plans. **Right-click → Switch to…** to pick a plan directly. The right-click menu also shows the active plan.
4. To run it at sign-in, check **Settings → App preferences → Start with Windows**. Windows may ask for administrator approval for elevated functionality.

**Upgrading?** Exit the old app from the tray, back up its executable, and replace the file in the same folder using the same filename. This keeps the existing shortcut and startup path valid. Preferences are separate from the executable.

## Use it from the system tray

Look for the icon next to the clock, or click **^** to find it under hidden icons. The icon represents the **active plan**: Balanced shows a dial, Desktop Docking Station shows a monitor, and Always On shows a bolt. Hover over it to read the plan name.

| Balanced in the Windows tray | Desktop Docking Station in the Windows tray |
| --- | --- |
| ![Balanced dial icon highlighted next to the clock, with the Balanced tooltip](screenshots/23-balanced-tray.png) | ![Desktop monitor icon highlighted next to the clock, with the Desktop Docking Station tooltip](screenshots/22-desktop-docking-station-tray.png) |

**Left-click** to cycle through your chosen plans. **Right-click** to open the menu, then use **Switch to…** to pick one directly. When a temporary keep-awake session is running, the tray uses a green bolt and the right-click menu shows that the session is active.

| Right-click menu | During a keep-awake session |
| --- | --- |
| ![Tray menu showing Balanced, Settings, Switch to, Keep awake temporarily, and Exit](screenshots/v2.1.0/tray-context-menu.png) | ![Tray menu showing Balanced is still the active plan and the keep-awake session is checked](screenshots/v2.1.0/tray-keep-awake-menu.png) |

![Built-in tray icons for Desktop Docking Station, Laptop On The Go, Always On, Night, Balanced, Energy Saving, TV / Beamer, and an active keep-awake session, shown on dark and light backgrounds](screenshots/v2.1.0/tray-plan-icons.png)

## Arrange your plans and icons

Open **Settings → Plan cycle and shortcuts → Edit plans, order and icons…** to assign plans, add custom slots, and choose what the left-click cycle includes. **Move up/down** changes the left-click order only: **Switch to…** stays in slot order.

The built-in profiles include Desktop Docking Station, Laptop On The Go, Always On, Night, Balanced, and Energy Saving. You can assign existing Windows plans to slots. Custom slots accept independent PNG or ICO images for dark and light backgrounds: replacing one leaves the other alone. An unset or unreadable variant uses a fallback rather than inverting the other image.

![Plan editor showing cycle order and image controls for dark and light backgrounds](screenshots/v2.1.0/plan-editor.png)

**Long-click shortcuts** let either mouse button temporarily switch to a chosen plan. Hold the same button again to return to the previous plan.

## Edit AC and battery settings side by side

Open **Settings → Windows power settings** and choose a plan. Set power-button, sleep-button, and lid behavior, plus display, lock-screen, sleep, hibernate, and unattended sleep timeouts. Changes are staged until you select **Apply**. Selecting a plan in this window does not activate it. If Windows cannot read a setting, the corresponding control is disabled.

![Power settings showing plugged-in and on-battery columns for the same plan](screenshots/v2.1.0/power-settings.png)

## Keep the computer awake without changing its plan

Choose **Keep awake temporarily** in the tray menu:

- **For a set time:** Enter a duration.
- **Until a task finishes:** Choose a window, a process, or estimated read/write activity. Then choose what happens at the end and how the display and screen saver should behave.

The default end action keeps your current plan and does nothing else. **Stop session** also skips the end action. Activity monitoring measures the selected app's I/O, not a specific website or download. A transfer session stops without performing its end action if it sees no initial activity within five minutes, or if readings are unavailable for two continuous minutes. Start with **No action** when trying activity monitoring.

![Keep-awake wizard with separate steps for what to watch, the end action, and screen behavior](screenshots/v2.1.0/keep-awake-watch.png)

![Keep-awake screen step with separate display-off and screen-saver controls](screenshots/v2.1.0/keep-awake-screen.png)

## Other settings

- **Screen saver:** Apply changes to the active plan or to all plans. Replacing per-plan settings requires confirmation. The app does not change Windows lock/password requirements.
- **TV / Projector:** Choose whether the TV / Beamer plan preserves, duplicates, extends, or uses only the external display. The menu reports skipped projection and restoration failures.
- **Night Light and Energy Saver:** These integrations depend on the Windows version and available device features. The app also offers English and Spanish and automatic or manual tray-icon contrast.
- **Startup:** The app-managed scheduled task can still launch on demand when its sign-in trigger is off. Upgrading can remove a verified, redundant legacy entry for this app.

## Build, verify, and troubleshoot

The project uses C#, Windows Forms, and the Windows power APIs. It is designed for compatible Windows 10 and 11 desktops; supported settings depend on hardware, policy, and Windows version. Keep the C# sources, manifest, and icon files together, then run `Build.bat`. The resulting source build is named `Switch Power Plan.exe`.

To run the automated checks, use `"Switch Power Plan.exe" /self-test` in Command Prompt. With the build files alongside it, the app writes `Self-test.txt` and does not perform sleep, shutdown, or projection changes. Settings are in `%APPDATA%\SwitchPowerTray\config.txt`; back up that file before migrating. Custom icons reference their original files, so back up those images separately.

The download contains the portable executable, a quick-start note, and the license. SHA-256 of the ZIP:

```text
ea01a86cad701f1c51f6e48da782a38ccc77567205633b61486f690ea14f94f1
```
