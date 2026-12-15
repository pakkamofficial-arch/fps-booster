# MSI App Player Integration Guide

APZZ ULTIMATE is completely independent of MSI App Player and never modifies, patches, replaces, or deletes MSI App Player or Free Fire files.

## Dynamic Detection
- Enumerates active processes (`HD-Player`, `MSI App Player`, `Bluestacks`, `HD-MultiInstanceManager`) and matches executable paths and window titles.
- Discovers MSI installations automatically from Windows Registry (`BlueStacks_msi5` / `BlueStacks_msi2`) and standard directories, or uses a user-configured path saved in **MSI App Player Integration**.
- Detects Free Fire activity when visible window titles or launch arguments match `Free Fire` / `com.dts.freefireth` / `com.dts.freefiremax`.
- Automatically handles MSI closing unexpectedly (stops PresentMon capture) and MSI restarting with a new PID (reconnects live monitoring cleanly).
