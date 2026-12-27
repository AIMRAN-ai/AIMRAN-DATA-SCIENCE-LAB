# AIMRAN local accounts and runtime operations

## Set up the first administrator

1. Start AIMRAN on Windows or open the local web app. Choose **Sign in** and then **Administrator**.
2. On the machine hosting the app, open `%APPDATA%\AIMRAN Lab\Database\aimran-lab.db.setup` under the account running AIMRAN. If the web host uses a custom `AIMRAN_DB_PATH`, use the setup file in that directory.
3. Enter the setup code and create a password. The file is generated when the setup screen opens. AIMRAN checks for an existing administrator inside the registration transaction and consumes the file after success.
4. Other people can choose **Create account** and receive Viewer access. From **Profile** choose **Manage accounts**, select a different member, review the permissions and confirm a role change with your own password. A second administrator is created by promoting an existing account.

Protect the host account, database directory and recovery files. Anyone able to read the setup file before initialization can use it. Anyone able to modify the SQLite database directly has control over local accounts. Keep the web app local to trusted users. Do not expose this configuration as a public identity service.

## Account behavior

- Each web circuit or main Windows WebView has its own sign-in. A fresh window or full page reload requires a new sign-in. The desktop and web hosts share accounts when they point to the same database.
- New passwords have a 15-character minimum and a 72-byte UTF-8 maximum. Five failed credential checks lock the account for 15 minutes. Sessions use a 30-minute inactivity timer and an eight-hour lifetime. A changed password or role invalidates the previous credentials on revalidation.
- **Profile** supports email and password changes. Email is optional and is not used for authentication or password recovery.
- Guests have a local workspace preview. Higher-risk tools and user management require administrator access. Managed isolation blocks arbitrary code and live package changes even for administrators.
- Shared projects remain shared application data. Local roles do not provide separate operating system identities or tenant isolation. Collaboration connections require a signed-in non-Viewer member on the loopback web host.

## Read the runtime panel

Choose **Runtimes** in the title bar or click the service indicators in the status bar. Latency is the duration of a local probe. First launch can include runtime initialization. Wait for the 15-second refresh or use **Refresh**. Administrators can start missing managed services when the Windows isolation installation is present.

| Indicator | Default port | Check |
| --- | --- | --- |
| FastAPI | 8100 | Python AI service health and identity |
| Python | 8100 | A fixed NumPy and pandas calculation returning 14 |
| Rust | 8200 | Resource and data service health and identity |
| R | 8300 | R Plumber service health and identity |

FastAPI and Python share a worker. A healthy HTTP response alone does not mark Python ready. The separate control API on port 8000 is outside these four indicators. No indicator certifies every analysis function or provides a throughput benchmark.

## Separate control API

The optional Python control API uses its own in-memory accounts. Desktop and web account passwords are never copied to it. It requires PyJWT and passlib. Local startup without provisioned credentials creates no default administrator. In production, provide a private `SECRET_KEY` of at least 32 bytes and `ADMIN_PASSWORD` through the deployment secret store. An unconfigured development signing key changes on restart. Existing tokens without the new required claims expire on migration and require fresh sign-in.

The control API respects the existing trusted-local authentication setting. Keep it off untrusted networks. Its health includes a Celery connectivity check, so an isolated test without a Redis-backed worker reports degraded health even when the HTTP endpoints work.
