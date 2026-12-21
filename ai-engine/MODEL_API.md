# AIMRAN model API

Train, evaluate and predict with a local scikit-learn pipeline. The same three POST routes are used by the [C# gateway](../AimranDataScienceLab.Gateway/Clients/PythonEngineClient.cs). The [request and response records](../AimranDataScienceLab.Gateway/IPythonEngineClient.cs) use snake_case on the wire.

## Run locally

Start in `ai-engine` with Python 3.12 in a fresh virtual environment.

```sh
python -m pip install -r requirements-models.txt
python -m unittest discover -s tests -v
python iris_demo.py
python -m uvicorn main:app --host 127.0.0.1 --port 8100
```

The interactive schema is at [localhost:8100/docs](http://127.0.0.1:8100/docs). The smaller dependency file covers the app imports and model tests. The full lab dependency list includes additional frameworks.

**Local use only.** The existing app also exposes code execution and package operations. Keep it on loopback in a trusted workspace. Do not expose the app to untrusted users or mount an untrusted model directory.

## Try all three routes

Run this in the same working directory in another terminal. The example uses the default data root. It writes a small training table and a separate evaluation table.

```python
import httpx
import pandas as pd

pd.DataFrame({"length": range(1, 51), "cost": [3*x + 2 for x in range(1, 51)]}).to_csv(
    "training.csv", index=False
)
pd.DataFrame({"length": [51, 52], "cost": [156, 157]}).to_csv("test.csv", index=False)


def post(route, **payload):
    response = httpx.post("http://127.0.0.1:8100/api/models/" + route,
                          json=payload, timeout=120)
    response.raise_for_status()
    return response.json()


run = post("train", dataset_path="training.csv", target_column="cost",
           algorithm="linear_regression", framework="scikit-learn",
           train_test_split=0.8, random_state=42)
print(run)
model = run["model_path"]
print(post("evaluate", model_path=model, test_dataset_path="test.csv"))
print(post("predict", model_path=model, input_data=[{"length": 53}]))
```

The evaluation MAE should be about 1 and the prediction about 161. The two test labels deliberately differ from the fitted line.

## Inputs and storage

- Set `AIMRAN_DATA_DIR` to a dedicated directory for trusted local datasets. It defaults to the working directory. Both relative and absolute paths must resolve under it. Supply CSV, TSV, JSON records, XLSX or Parquet tables with named columns and a file size up to 64 MiB.
- `target_column` defaults to the last column. The legacy hyperparameters dictionary can also carry `target_column` and `random_state`. A seed in that dictionary takes precedence. Missing labels are rejected. Remove IDs, leakage columns and irrelevant predictors before training.
- `train_test_split` is the **training fraction**, strictly between 0 and 1. The seed defaults to 42. Classification uses a stratified split and requires each class in both partitions. For time-dependent or grouped data, prepare a separate evaluation set using an appropriate split.
- Numeric features use median imputation and standardization. Categories use most-frequent imputation and one-hot encoding with up to 256 categories per feature. Unseen categories are ignored. Transformations are fitted on training rows only.
- `model_path` is a generated filename relative to `AIMRAN_MODEL_DIR` (default `~/.aimran/models`). Pass it back unchanged. The .skops file holds the pipeline, feature schema, target and task. Keep the directory private, persistent and writable only by the service account. Reuse the same library versions when loading. Retrain after upgrades. To retire a model, delete its file after use.

## Model choices

Set `framework` to `scikit-learn` or `sklearn`. Algorithm names ignore case, spaces, hyphens and underscores.

| Algorithm | Task | Accepted hyperparameters |
| --- | --- | --- |
| logistic_regression | Classification | C, max_iter |
| linear_regression | Regression | fit_intercept |
| ridge | Regression | alpha, fit_intercept |
| decision_tree | Either | max_depth, min_samples_leaf, min_samples_split |
| random_forest | Either | Same as decision_tree, plus n_estimators (1–500) |

For tree models, specify `task` as `classification` or `regression`, or append `Classifier` or `Regressor` to the algorithm. Without a task, discrete labels imply classification and continuous targets imply regression. Explicitly select regression for integer-valued quantities. Hyperparameters must use JSON numeric or boolean values. Unknown settings are rejected.

## Read the responses

- **Train** returns the model handle, task, columns, training duration in seconds, partition sizes and holdout metrics. The holdout rows remain outside the fitted model.
- **Evaluate** uses every row of a separately supplied labeled table without fitting again. Classification returns accuracy and support-weighted F1. Regression returns MAE, MSE and RMSE, plus R² when the target varies across at least two observations.
- **Predict** takes 1–10,000 records with exactly the original feature names. Key order can vary. Use null for a missing value. Predictions follow input order. For classification, the columns of `class_probabilities` follow `classes`. The flat `probabilities` list gives P(classes[1]) for binary cases and the highest class probability for multiclass cases. Regression returns null probability fields.
- Invalid inputs return 422. Paths outside the data root return 403, missing files 404, incompatible models 409 and oversized datasets 413.

## Reproduce the portfolio result

[iris_demo.py](iris_demo.py) uses the Iris measurements distributed with scikit-learn. It sets 30 flowers aside, passes 120 to the training endpoint, and fits logistic regression on 96 of them. The internal validation set has 24 flowers. All splits use stratification and seed 42. The script calls evaluation and prediction on the untouched 30 rows and writes `iris-model.json` with the fitted coefficients, scaling parameters, class order, sample predictions and scores. It checks the exported probabilities against the API.

In the reference run with scikit-learn 1.7.0, validation accuracy was 23/24 and independent test accuracy was 28/30, with a test weighted F1 of 0.9333. The two errors confused versicolor and virginica. This is one small test split. The browser runs the exported model locally. The Python service handles training and evaluation.

The measurements come from the scikit-learn edition of R. A. Fisher’s Iris dataset, based on “The use of multiple measurements in taxonomic problems” (1936). The example renames the columns and exports a held-out subset.
