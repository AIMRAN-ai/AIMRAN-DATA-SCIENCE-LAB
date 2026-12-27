# Aimran Data Science Lab - Documentation

**[Architecture by version](versions/README.md)** | [Project map for AI tools](versions/map.json)

## 📋 Table of Contents
1. [Architecture Overview](#architecture-overview)
2. [Getting Started](#getting-started)
3. [Project Structure](#project-structure)
4. [Core Components](#core-components)
5. [API Documentation](#api-documentation)
6. [Deployment Guide](#deployment-guide)
7. [Testing](#testing)
8. [Monitoring & MLOps](#monitoring--mlops)
9. [Contributing](#contributing)
10. [v3.1 Architecture](system_architecture_v3.md)
11. [v3.1 Implementation Plan](implementation_plan_v3.1.md)

---

## Architecture Overview

The Aimran Data Science Lab follows a modular, scalable architecture:

The current architecture and implementation contract are documented in
[`system_architecture_v3.md`](system_architecture_v3.md) and
[`implementation_plan_v3.1.md`](implementation_plan_v3.1.md). They define the three
platform modes — Solo Local, Offline-First + Online, and Production-Ready — plus the
managed extension/package lifecycle and administrator settings workflow.

```
┌─────────────────────────────────────────────────────────────┐
│                    Data Science Lab                          │
├─────────────────────────────────────────────────────────────┤
│                                                               │
│  Data Layer      Feature Layer      Model Layer   API Layer  │
│  ├─ Loaders      ├─ Engineering     ├─ Base       ├─ FastAPI │
│  ├─ Storage      ├─ Selection       ├─ Train      ├─ Routes  │
│  └─ Validators   └─ Transformers    └─ Predict    └─ Schemas │
│                                                               │
│  ┌──────────────────────────────────────────────────────────┤
│  │            MLOps & Monitoring Layer                       │
│  │  ├─ MLflow Tracking  ├─ DVC Version Control             │
│  │  ├─ Metrics          ├─ Alerts                          │
│  │  └─ Logging          └─ CI/CD                           │
│  └──────────────────────────────────────────────────────────┘
│
│  ┌──────────────────────────────────────────────────────────┤
│  │            Infrastructure Layer                           │
│  │  ├─ Docker           ├─ PostgreSQL                      │
│  │  ├─ Kubernetes       ├─ MLflow Server                   │
│  │  └─ GitHub Actions   └─ Jupyter Lab                     │
│  └──────────────────────────────────────────────────────────┘
│
└─────────────────────────────────────────────────────────────┘
```

---

## Getting Started

Run commands from the repository root. Choose the application you want to start.

### Python API and dashboard

Follow the [Python installation steps](../README.md#-getting-started) with Python 3.10 or newer. Use [the environment template](../.env.example) to configure local services. Keep existing `.env` settings when updating a checkout.

| Application | Command | Local address |
| --- | --- | --- |
| FastAPI | `python -m uvicorn src.api.main:app --reload` | [API docs](http://localhost:8000/docs) |
| Streamlit | `python -m streamlit run ui/dashboard.py` | [Dashboard](http://localhost:8501) |

To run both, activate the environment in two terminals and start one command in each. For containers, see the [deployment guide](#deployment-guide).

### Blazor web app

With the .NET 10 SDK installed, start the HTTP profile.

```powershell
dotnet run --project "AIMRAN Data Science Lab/AimranDataScienceLab.Web" --launch-profile http
```

Open [localhost:5290](http://localhost:5290) once the server starts. The [launch profiles](../AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Web/Properties/launchSettings.json) also define an HTTPS option on port 7290.

## Project Structure

| Goal | Guide |
| --- | --- |
| Find a source file or test | [Directory structure](../DIRECTORY_STRUCTURE.md) |
| Trace a feature across components | [Architecture by version](versions/README.md) |
| Work on the web or desktop app | [.NET documentation index](../AIMRAN%20Data%20Science%20Lab/DOCUMENTATION_INDEX.md) |
| Compare the design with planned work | [Platform design](system_architecture_v3.md) · [Implementation plan](implementation_plan_v3.1.md) |
| Review performance | [Optimization guide](OPTIMIZATION.md) |
| Read background material | [Handbook source](handbook.tex) · [Research reports](research/) |

---

## Core Components

### 1. Data Loading & Preprocessing (`src/data/`)

```python
from src.data.loaders import DataLoader, Preprocessor

# Load data
loader = DataLoader(data_path="./data")
df = loader.load_dataset("sample.csv")

# Clean and preprocess
clean_df = Preprocessor.clean_data(df, drop_na=False)
scaled_df, scaler = Preprocessor.scale_features(clean_df)
```

### 2. Feature Engineering (`src/features/`)

```python
from src.features.engineering import FeatureEngineer, FeatureSelector

# Create features
engineer = FeatureEngineer()
df = engineer.create_polynomial_features(df, columns=['col1', 'col2'], degree=2)
df = engineer.create_interaction_features(df, columns=['col1', 'col2', 'col3'])

# Select top features
selector = FeatureSelector()
top_features = selector.select_top_features(X, y, n_features=10)
```

### 3. Model Development (`src/models/`)

```python
from src.models.base_model import BaseModel
from sklearn.ensemble import RandomForestClassifier

# Train model
model = RandomForestClassifier(n_estimators=100)
model.fit(X_train, y_train)

# Wrap in BaseModel
base_model = BaseModel(model_type="classifier")
base_model.model = model
base_model.is_trained = True

# Evaluate
metrics = base_model.evaluate(X_test, y_test)
print(metrics)

# Save/Load
base_model.save("models/model.pkl")
base_model.load("models/model.pkl")
```

### 4. REST API (`src/api/`)

The FastAPI application provides RESTful endpoints:

- `GET /` - Root endpoint
- `GET /health` - Health check
- `GET /models` - List models
- `POST /predict` - Make predictions
- `POST /upload` - Upload data files
- `GET /status` - System status

See [API Documentation](#api-documentation) for detailed endpoints.

### 5. Training Pipeline (`pipelines/`)

```python
from pipelines.training_pipeline import ModelTrainingPipeline

pipeline = ModelTrainingPipeline()
model, metrics = pipeline.run_pipeline(
	data_filepath="data/raw/sample.csv",
	model_type="random_forest",
	save_path="models/model.pkl"
)
```

---

## API Documentation

### Base URL
```
http://localhost:8000
```

### Endpoints

#### Health Check
```
GET /health
```
Response:
```json
{
  "status": "healthy",
  "version": "0.3.0",
  "environment": "development"
}
```

#### Make Prediction
```
POST /predict
Content-Type: application/json

{
  "features": [1.0, 2.0, 3.0, 4.0],
  "model_id": "default"
}
```
Response:
```json
{
  "prediction": 0.95,
  "probability": [0.05, 0.95],
  "model_id": "default"
}
```

#### Upload Dataset
```
POST /upload
Content-Type: multipart/form-data

file: <binary data>
```
Response:
```json
{
  "filename": "data.csv",
  "rows": 1000,
  "columns": ["col1", "col2", "col3"],
  "shape": [1000, 3]
}
```

#### List Models
```
GET /models
```
Response:
```json
{
  "models": [
	{
	  "id": "default",
	  "name": "Default Model",
	  "status": "active"
	}
  ]
}
```

---

## Deployment Guide

### Docker Deployment

```bash
# Build image
docker build -t aimran-lab:latest .

# Run container
docker run -p 8000:8000 -p 8888:8888 -v $(pwd)/data:/app/data aimran-lab:latest

# Using Docker Compose
docker-compose up -d
```

### Production Deployment

For production deployment:

1. **Update environment**: Set `ENVIRONMENT=production` in `.env`
2. **Configure logging**: Set `LOG_LEVEL=WARNING`
3. **Setup database**: Configure PostgreSQL connection
4. **Enable HTTPS**: Configure SSL certificates
5. **Deploy**: Use Kubernetes or cloud provider (AWS, GCP, Azure)

---

## Testing

```bash
# Run all tests
make test

# Run specific test file
pytest tests/test_models.py -v

# Run with coverage
pytest tests/ --cov=src --cov-report=html
```

---

## Monitoring & MLOps

### MLflow Tracking
```bash
# Start MLflow UI
mlflow ui --host 0.0.0.0 --port 5000

# Access at http://localhost:5000
```

### Data Versioning with DVC
```bash
# Track dataset
dvc add data/raw/dataset.csv

# Push to remote
dvc push

# Pull data
dvc pull
```

---

## Contributing

See [Contributing Guide](../CONTRIBUTING.md) for development setup and workflow.

---

## Support & Issues

When reporting a problem, include the component, version, steps to reproduce and expected behavior. Remove credentials from logs before sharing them.

---

## License

See the [project license](../LICENSE).
