# Switch Power Plan 2.1.0

- Replaces the nested power settings menus with one window per plan and separate AC and battery columns.
- Makes plan assignments, cycle order, and independent PNG/ICO variants editable in one place.
- Adds bounded transfer monitoring and a three-step keep-awake wizard. Temporary sessions keep the current power plan and can preserve, enable, or disable the screen saver.
- Makes the startup switch reflect the app's real sign-in state and consolidates redundant legacy startup entries.
- Adds explicit screen-saver Apply/Cancel, guardrails for all-plan changes, and status messages for projection and plan-switch failures.

The final build passed 129 automated checks. The ASUS test installation preserved its power-plan preferences. Hardware-dependent features can still behave differently across systems.

**Upgrade:** Exit the older app first, then replace its executable in place, retaining the existing filename. See the [README](README.md) for the portable download, walkthrough, and checksum.
