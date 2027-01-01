# Changelog

All notable changes to this project will be documented in this file.

## [Unreleased]

### Added
- AI control page: tools on this computer, such as Codex and OpenCode, can work in the lab over MCP, with a setup to copy for each. See docs/ai-control.md.
- AI chat beside the workbench, with Ollama or your own Claude, OpenAI or Gemini key. It shows each action it takes in the lab, and gets
  the numbers behind the charts it draws, with their pictures if its model can see.
- Marketplace: add AI tool servers, Python packages and Hugging Face models after seeing their source, version and permissions. VS Code extensions are listed as not compatible.
- The offline Windows app runs Python and R code, and adds Python packages, after you approve or press Run. Its engines still refuse both.
- Approval cards for training, installs, code, deletions and other risky steps; undo and an activity log for the rest.
- Pages ask before they delete something, and name what goes with it, such as a dataset's experiments and models.
- The cleaning page lets you say whether 03/04/2025 is 3 April or 4 March.
- A model test warns when the model has learned from the same data, because the scores are then too good.

### Changed
- The Marketplace page no longer needs the platform service on port 8000, and no longer searches Conda, crates.io and NuGet, which the lab can't install from.
- Imports, cleaning, profiles, training, model tests and charts work on the real data. Cleaning saves a new version, and
  shows examples of what it changed.
- Open pages show what an AI changes in the lab at once, and keep what you were typing.
- A date that could be read two ways follows the other dates in its column. Only when they don't tell does your choice count.
- The Python MCP server on port 8900 now needs a secret (`AIMRAN_MCP_TOKEN`, or `data/mcp.token`), stays inside the project,
  and refuses actions set to "confirm", such as promoting a model or running most commands.

### Fixed
- Code with harmless names such as `model.eval()`, `df.eval()` or `text_retrieval()` runs. It was mistaken for the blocked `eval(`.
- Installations whose engines run no code say so, instead of failing with an unclear message.
- The Plugins page opens on a computer without Python or Rust.
- Random forests and decision trees predict whole-number columns, such as sales, as amounts. They were treated as categories and usually refused.
- The command search works on tool pages, and closes when a page opens.
- The Windows app's engines end with it, even when it crashes. One could keep running, use memory and lock the app's folder.
- Button labels on the cleaning, Extensions, Azure and Admin pages can be read. They were dark on dark.
- Dialogs scroll when they are taller than the window. Their buttons could be out of reach.
- The Settings page says that it is only a preview and saves nothing.
- Rolling back an agent session without naming one no longer restores every snapshot ever taken.
- The Python MCP server's `git_diff` leaves out protected files, such as `.env` and databases, and everything outside the project.

## [0.3.0] - 2024-01-XX

### Added
- Initial project structure with modular architecture
- Data loading and preprocessing utilities
- Feature engineering and selection module
- Base model class with training/evaluation support
- FastAPI REST API with health checks and prediction endpoints
- MLflow integration for experiment tracking
- DVC support for data versioning
- Docker and Docker Compose configuration
- Comprehensive test suite
- GitHub Actions CI/CD pipeline
- Complete documentation and contributing guide
- Makefile for common operations

### Components
- **Data Layer**: CSV/Parquet loading, cleaning, and validation
- **Feature Engineering**: Polynomial features, interactions, aggregations, lag features
- **Models**: Base model class, RandomForest, GradientBoosting support
- **API**: FastAPI with Pydantic validation and CORS support
- **MLOps**: MLflow tracking, DVC versioning, comprehensive logging
- **Infrastructure**: Docker containerization, PostgreSQL support, Jupyter Lab

### Documentation
- Architecture overview with system design diagrams
- Installation and setup guide
- API documentation with examples
- Development setup and contribution guidelines
- Deployment guide for production

[0.3.0]: https://github.com/your-org/aimran-data-science-lab/releases/tag/v0.3.0
