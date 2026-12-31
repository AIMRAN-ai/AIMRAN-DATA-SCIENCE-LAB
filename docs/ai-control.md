# AI control

Tools on your computer can work in the lab for you: load, clean and profile data, train and compare models, draw charts, and
manage experiments, files and packages.

## Chat in the lab

Select **AI chat** at the top of the workbench and choose an AI:

- **Ollama** needs no key. Install it, then get a model that can use tools, for example `ollama pull qwen3`. `OLLAMA_HOST` is respected.
  Models that Ollama runs in its own cloud, or on another computer, are labelled. Without a graphics card, be patient: on a test computer
  with four processor cores, the first answer of a 3 GB model took over two minutes, and each later step between ten seconds and two minutes.
- **Claude, OpenAI or Gemini** use your own key, and that company bills you. The key is stored encrypted, for your account in the lab only.

The line under the text box says where your messages, and the data the AI reads, are sent. Each step appears in the chat with its
exact arguments and result, with **Undo** where that is possible. Changing the model starts a new chat, so a chat is never sent to a
second company. Chats aren't saved: signing out or reloading the page clears them.

With each chart it draws, the AI gets the numbers behind it, such as a correlation or the value of each bar, because a small model easily
misreads a picture. It gets the picture too if its model can see. For Ollama that takes a model with vision, such as `ollama pull qwen3-vl`.

## Connect a tool

1. Sign in to the lab and open **AI control**.
2. Choose Codex, OpenCode, Claude Code, Cursor, VS Code or another tool, and select **Connect a tool**.
3. Copy the setup to the place the page names, and restart the tool. It holds a secret that is shown once.
4. The page says when the tool has connected. **Test the lab's side** checks the lab without the tool.

The setups for Codex, OpenCode and Claude Code were tested with the real programs. Those for Cursor and VS Code follow their documented format.

Codex asks in its own window too, before a step that waits for you in the lab. `codex exec` has nobody to ask and refuses such steps
itself. If you want only the lab to ask, add `default_tools_approval_mode = "approve"` under `[mcp_servers.aimran-lab]`.

OpenCode stops waiting for its AI after five minutes. A local AI without a graphics card can need longer for its first answer. Then add
`"headerTimeout": false` to the `options` of that provider in `opencode.json`.

The lab must be open, with you signed in. Viewers can't use AI control. Nothing listens until a tool is connected, and then only on
`127.0.0.1`, port 8901. Set `AIMRAN_MCP_PORT` to use another port. **Disconnect** makes a secret useless at once.

## What it may do

| | |
|---|---|
| Runs at once | Reading: lists, previews, profiles, outliers, model tests, predictions, files |
| Runs at once, and can be undone | Import from the lab's folder, clean, chart, create a project or experiment, write a file |
| Waits for you | Train, run code, install or remove a package, add a tool server, download a model, use a tool from an added server, mark a model, start or stop an engine, delete, import from elsewhere |
| Never | Delete a model, or anything a trained model depends on |

A request waits ten minutes. Signing out or closing the lab cancels it. The card shows the exact arguments; read code before you
approve it, because it runs with your account's rights and the file limits below don't apply to it.

Code starts in the lab's folder, each time in a new process, and is stopped after five minutes. The lab refuses a few commands, such as
`os.system(` and `eval(`, before it asks you. That catches accidents. It is no protection against harmful code, so your reading is what counts.

**In the offline Windows ZIP**, the app starts the bundled Python or R itself, and only after you approve or press **Run**. Its engines, which other
programs on the computer can reach, still refuse code and package changes. Managed and isolated installations
([local runtimes](local-runtimes.md)) run no code at all.

File tools stay in the lab's folder (**Lab status** and the environment variable `AIMRAN_WORKSPACE` name it) and never open keys, `.env` files, databases or
`.git`. What a tool reads may be sent to the AI service behind it.

## Marketplace

**Marketplace** adds things from public sites. The lab doesn't review them. **Review** shows the source, version, permissions and, for a
tool server, the exact command, before anything is added.

- **AI tool servers** come from the MCP registry. The lab starts npm packages with `npx` (needs Node.js) and PyPI packages with `uvx`
  (needs uv), at an exact version, or connects to a server over https. Docker images aren't supported, nor are servers that need a
  sign-in on a web page. A server runs with your account's rights. It isn't given the lab's own keys and settings, and keys you type in are stored
  encrypted. Its tools join your next chat in the lab, and each use waits for your approval. Codex and other connected tools don't see them.
- **Python packages** come from PyPI, by exact name, for the code that the lab runs. In the offline Windows ZIP they go into
  `%LOCALAPPDATA%\AIMRAN Lab\Packages`, only ready-made ones (wheels) can be added, and the bundled packages stay as they are. Cleaning, charts
  and training use the bundled ones.
- **Models** come from Hugging Face: a GGUF file goes into Ollama, other files into `models/` in the lab's folder, checked against
  their hash. Files that can run code when opened, such as `.bin` and `.pkl`, are left out. Models that ask you to sign in aren't supported.
- **VS Code extensions** are only listed. The lab's editor can't run them.

## The Python server

`python -m uvicorn src.mcp.server:app --host 127.0.0.1 --port 8900` serves the separate Python platform, not the workbench. It has no window to
ask in, so it refuses everything that needs approval.
