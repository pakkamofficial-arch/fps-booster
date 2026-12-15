# Backup & Restore Guide

## Pre-Boost Snapshots
Every **START BOOST** execution creates a pre-boost checkpoint snapshot in SQLite and `%LocalAppData%\APZZUltimate\Backups\` recording the active Windows power scheme GUID and MSI process priority before making any changes.

## Manual Checkpoints & Validation
1. Open **Backup & Restore**.
2. Enter a checkpoint name and click **Create Snapshot**.
3. Select any backup and click **Validate Backup** to verify JSON integrity and file presence.
4. Click **Restore Selected** to revert Windows power plan and process priority settings.

## Unexpected Shutdown Recovery
If APZZ or Windows restarts while a boost session was active (leaving an unrestored `PreBoost` snapshot), APZZ automatically detects it on next launch and displays the **Unexpected Shutdown Recovery** banner on the Command Dashboard.
