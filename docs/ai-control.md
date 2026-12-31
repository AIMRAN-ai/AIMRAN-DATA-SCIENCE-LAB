# AI control

Tools on your computer can work in the lab for you: load, clean and profile data, train and compare models, draw charts, and
manage experiments, files and packages.

## Connect a tool

1. Sign in to the lab and open **AI control**.
2. Choose the tool and select **Connect a tool**.
3. Add an MCP server (streamable HTTP) to the tool, with the address and secret shown. The secret is shown once.

The lab must be open, with you signed in. Viewers can't use AI control. Nothing listens until a tool is connected, and then only on
`127.0.0.1`, port 8901. Set `AIMRAN_MCP_PORT` to use another port. **Disconnect** makes a secret useless at once.

## What it may do

| | |
|---|---|
| Runs at once | Reading: lists, previews, profiles, outliers, model tests, predictions, files |
| Runs at once, and can be undone | Import from the lab's folder, clean, chart, create a project or experiment, write a file |
| Waits for you | Train, run code, install or remove a package, mark a model, start or stop an engine, delete, import from elsewhere |
| Never | Delete a model, or anything a trained model depends on |

A request waits ten minutes. Signing out or closing the lab cancels it. The card shows the exact arguments; read code before you
approve it, because it runs with your account's rights and the file limits below don't apply to it.

File tools stay in the lab's folder (**Lab status** and the environment variable `AIMRAN_WORKSPACE` name it) and never open keys, `.env` files, databases or
`.git`. What a tool reads may be sent to the AI service behind it.

## The Python server

`python -m uvicorn src.mcp.server:app --host 127.0.0.1 --port 8900` serves the separate Python platform, not the workbench. It has no window to
ask in, so it refuses everything that needs approval.
