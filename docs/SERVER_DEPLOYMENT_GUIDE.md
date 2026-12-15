# APZZ ULTIMATE — MongoDB Atlas & Render Central Licensing Deployment Guide

Cross-laptop activation (`Admin Console` on Laptop A → `APZZUltimate.exe` on Customer Laptop B) uses your Express Central Licensing API connected **exclusively** to **MongoDB Atlas** (`process.env.MONGODB_URI`).

## Security Guarantees

- **Zero database credentials or secrets in `APZZUltimate.rar`**: The customer package contains only `APZZUltimate.exe` (3.02 MB RAR total), `apzz-client.json`, `trusted-authority.pub.pem`, and `README.txt`.
- **No hardcoded credentials**: `MONGODB_URI`, `APZZ_ADMIN_API_TOKEN`, and `APZZ_SIGNING_PRIVATE_KEY_PEM` are read strictly from environment variables and `.env` is ignored by `.gitignore`.
- **Private signing key stays strictly on the server**: Embedded customer verification key (`421D2C84C1F4432C`) only verifies server signatures.

---

## Step 1: Configure MongoDB Atlas

1. In MongoDB Atlas, create a Database User with Read/Write permissions on database `apzz_licensing`.
2. In **Network Access**, allow your Render outbound IPs (or `0.0.0.0/0` with strong credentials + TLS).
3. Copy your SRV connection string (`mongodb+srv://<username>:<password>@<cluster>.mongodb.net/apzz_licensing?retryWrites=true&w=majority`).
   > Never commit `.env` or paste `MONGODB_URI` into GitHub or customer builds.

---

## Step 2: Deploy `server/` on Render

1. Push your repository to GitHub (`.gitignore` excludes `.env`, `node_modules/`, `bin/`, `obj/`).
2. In Render Dashboard, create a **Web Service** pointing to `APZZUltimate/server` (or use Blueprint `server/render.yaml`):
   - **Build Command**: `npm install --omit=dev`
   - **Start Command**: `node src/server.js` (binds `HOST=0.0.0.0` and `process.env.PORT`)
   - **Health Check Path**: `/health`
3. Add Render **Environment Variables**:
   ```text
   HOST=0.0.0.0
   MONGODB_URI=<your-mongodb-atlas-srv-uri>
   MONGODB_DB_NAME=apzz_licensing
   APZZ_ADMIN_API_TOKEN=<generate-strong-64-char-random-secret>
   APZZ_SIGNING_PRIVATE_KEY_PEM=<contents-of-apzz-signing.private.pem>
   OFFLINE_GRACE_HOURS=72
   ```
4. Verify live MongoDB connectivity:
   ```bash
   curl https://<your-render-service>.onrender.com/health
   ```
   Expected response (`HTTP 200`):
   ```json
   {
     "ok": true,
     "service": "APZZ ULTIMATE Central Licensing API",
     "mongodb": "connected",
     "database": "apzz_licensing"
   }
   ```

---

## Step 3: Connect `APZZAdminConsole.exe` (Laptop A) & Pack `APZZUltimate.rar`

1. Launch `release\Admin\APZZAdminConsole.exe` and open **Settings → Central Licensing Server**.
2. Set `https://<your-render-service>.onrender.com` and your `APZZ_ADMIN_API_TOKEN`, then click **Save & Test Central Server**.
3. Update `apzz-client.json` inside `APZZUltimate.rar`:
   ```powershell
   powershell -ExecutionPolicy Bypass -File "c:\Users\acer\Desktop\FPS BOOSTER\APZZUltimate\scripts\package-customer-rar.ps1" -ServerUrl "https://<your-render-service>.onrender.com"
   ```
4. Send customers **only `APZZUltimate.rar`** (plus Microsoft `.NET 10 Desktop Runtime (x64)` prerequisite note) and their 5-letter License Key.
