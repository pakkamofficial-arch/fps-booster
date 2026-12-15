# APZZ ULTIMATE — Professional Admin Console & Five-Letter License Guide

## 1. Initial Administrator Credentials

On first launch, `APZZAdminConsole.exe` automatically provisions these five administrator identities using unique 32-byte random salts and **PBKDF2-SHA256** (`310,000` iterations) without overwriting existing accounts or forcing password changes:

| Admin ID | Initial Password | Role | Key Permissions |
|---|---|---|---|
| `APZZ-ADMIN-01` | `Apzz@101` | Primary Administrator | Full Authority (`All`, including creating/resetting admin accounts) |
| `APZZ-ADMIN-02` | `Apzz@102` | License Operations Administrator | Create, View, Copy, Revoke, Export, Device Reset, Audit Logs |
| `APZZ-ADMIN-03` | `Apzz@103` | Customer Activation Administrator | Create, View, Copy, Revoke, Export, Device Reset, Audit Logs |
| `APZZ-ADMIN-04` | `Apzz@104` | Revocation & Support Administrator | Create, View, Copy, Revoke, Export, Device Reset, Audit Logs |
| `APZZ-ADMIN-05` | `Apzz@105` | Device Audit & License Administrator | Create, View, Copy, Revoke, Export, Audit Logs |

- Plaintext passwords are never stored in SQLite (`apzz.db`) or printed in logs.
- Optional password changes are available under **Admin Accounts -> Change My Password**.
- Accounts lock temporarily for **15 minutes** after 5 failed login attempts.

## 2. Five-Letter License Generation & One License = One PC

1. Open **Generate License** in the Admin Console sidebar.
2. Select **1 Day**, **30 Days**, **90 Days**, **180 Days**, **365 Days**, or **Lifetime**.
3. Click **GENERATE LICENSE** to mint a unique cryptographically random **5-letter uppercase key** (e.g., `QWERT`, `ABXKP`) backed internally by an **ECDSA P-256** digital signature.
4. In `APZZUltimate.exe`, the customer enters the 5-letter key and activates their PC:
   - The first eligible workstation is atomically bound (`One License = One PC`) inside a serializable SQLite transaction.
   - Any attempt to activate the same key on another PC is rejected with `License Already Used on Another PC`.
   - Administrators can view full device details, last validation timestamps, permanently revoke keys (with audit reason), or perform a **Controlled Device Reset** on non-revoked keys.

## 3. Offline Security Design Note

Without a centralized online activation server, a short 5-letter key relies on local brute-force rate limiting (60-second cooldown after 5 invalid attempts), ECDSA P-256 issuance verification, and transactional PC binding within the workstation SQLite store. Across completely air-gapped disconnected PCs, real-time remote revocation or cross-machine duplicate prevention cannot occur automatically unless signed license/revocation updates are transferred or shared.
