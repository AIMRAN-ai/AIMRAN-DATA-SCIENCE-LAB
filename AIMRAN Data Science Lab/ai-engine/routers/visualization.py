"""Charts as pictures, with Python code that draws the same picture."""

import base64
import io
from itertools import combinations

from fastapi import APIRouter
import numpy as np
import pandas as pd

from cleaning_ops import count, holds_dates
from modeling import data_path, read_table
from routers.models import validation
from schemas import VisualizationRequest, VisualizationResult

router = APIRouter()

BLUE = "#257de0"
STYLE = {
    "axes.axisbelow": True,
    "axes.edgecolor": "#c2c2c2",
    "axes.labelcolor": "#666666",
    "axes.spines.right": False,
    "axes.spines.top": False,
    "axes.titlecolor": "#191919",
    "axes.titlelocation": "left",
    "axes.titlepad": 14,
    "grid.color": "#e7e7e7",
    "xtick.color": "#666666",
    "ytick.color": "#666666",
}
READERS = {
    ".csv": "pd.read_csv({})",
    ".tsv": 'pd.read_csv({}, sep="\\t")',
    ".json": "pd.read_json({}, convert_dates=False)",
    ".parquet": "pd.read_parquet({})",
    ".xlsx": "pd.read_excel({})",
}
COMBINE = {
    "mean": "Average",
    "sum": "Sum",
    "median": "Median",
    "min": "Lowest",
    "max": "Highest",
    "count": "Number of rows",
}
MOST_GROUPS = 40
MOST_POINTS = 20_000


# Each function draws on a figure and returns the same steps as code. Names go into the code through
# repr, so a quote in a column name can't break it.


def scatter(frame, figure, request):
    x, y = column(request, "x_column"), column(request, "y_column")
    code = as_dates(frame, x)
    if not pd.api.types.is_datetime64_any_dtype(frame[x]):
        need_numbers(frame, x)
    need_numbers(frame, y)
    total, note = len(frame), ""
    if total > MOST_POINTS:
        frame = frame.sample(MOST_POINTS, random_state=0)
        code.append(f"df = df.sample({MOST_POINTS}, random_state=0)")
        note = f" ({MOST_POINTS:,} of {total:,} rows)"
    size = 36 if len(frame) <= 500 else 12
    ax = figure.subplots()
    ax.scatter(
        frame[x], frame[y], s=size, color=BLUE, alpha=0.7, edgecolors="white", linewidths=0.5
    )
    title = (request.title or f"{y} by {x}") + note
    finish(ax, title, x, y, "both")
    separators = separate(ax, "y", frame[y])
    return code + [
        "fig, ax = plt.subplots(figsize=(10, 6))",
        f'ax.scatter(df[{x!r}], df[{y!r}], s={size}, color="{BLUE}", alpha=0.7, edgecolors="white", linewidths=0.5)',
        *finish_code(title, x, y, "both"),
        *separators,
    ]


def line(frame, figure, request):
    data, x, label, code = grouped(frame, request)
    if len(data) > MOST_GROUPS and frame[x].dtype == object:
        raise ValueError(
            f"{x} has {len(data):,} different values, which is too many to read on a line chart. "
            "Choose a date or number column for the X axis."
        )
    marker = "o" if len(data) <= 30 else "None"
    ax = figure.subplots()
    ax.plot(data.index, data, color=BLUE, linewidth=2, marker=marker)
    title = request.title or f"{label} by {x}"
    finish(ax, title, x, label, "y")
    separators = separate(ax, "y", data)
    return code + [
        "fig, ax = plt.subplots(figsize=(10, 6))",
        f'ax.plot(data.index, data, color="{BLUE}", linewidth=2, marker="{marker}")',
        *finish_code(title, x, label, "y"),
        *separators,
    ]


def bar(frame, figure, request):
    data, x, label, code = grouped(frame, request)
    count = len(data)
    if count > MOST_GROUPS:
        raise ValueError(
            f"{x} has {count:,} different values, which is too many for bars. Use a line, scatter "
            f"or histogram chart, or a column with up to {MOST_GROUPS} different values."
        )
    labels = data.index.astype(str).str.slice(0, 40)
    title = request.title or f"{label} by {x}"
    ax = figure.subplots()
    if sum(labels.str.len()) > 90:  # Long names are easier to read beside the bars.
        height = round(min(0.7, 0.07 * count), 2)
        ax.barh(range(count), data, height=height, color=BLUE)
        ax.set_yticks(range(count), labels)
        ax.invert_yaxis()
        finish(ax, title, label, x, "x")
        drawing = [
            f'ax.barh(range({count}), data, height={height}, color="{BLUE}")',
            f"ax.set_yticks(range({count}), labels)",
            "ax.invert_yaxis()",
            *finish_code(title, label, x, "x"),
            *separate(ax, "x", data),
        ]
    else:
        width = round(min(0.7, 0.04 * count), 2)
        ax.bar(range(count), data, width=width, color=BLUE)
        ax.set_xticks(range(count), labels)
        ax.set_xlim(-0.5, count - 0.5)
        finish(ax, title, x, label, "y")
        drawing = [
            f'ax.bar(range({count}), data, width={width}, color="{BLUE}")',
            f"ax.set_xticks(range({count}), labels)",
            f"ax.set_xlim(-0.5, {count - 0.5})",
            *finish_code(title, x, label, "y"),
            *separate(ax, "y", data),
        ]
    return code + [
        "labels = data.index.astype(str).str.slice(0, 40)",
        "fig, ax = plt.subplots(figsize=(10, 6))",
        *drawing,
    ]


def histogram(frame, figure, request):
    name = request.x_column or number_columns(frame, request, 1)[0]
    need_numbers(frame, name)
    bins = (request.options or {}).get("bins", 30)
    if type(bins) is not int or not 1 <= bins <= 200:
        raise ValueError("bins must be a whole number from 1 to 200.")
    ax = figure.subplots()
    ax.hist(frame[name].dropna(), bins=bins, color=BLUE, rwidth=0.94)
    title = request.title or f"Spread of {name}"
    finish(ax, title, name, "Number of rows", "y")
    return [
        "fig, ax = plt.subplots(figsize=(10, 6))",
        f'ax.hist(df[{name!r}].dropna(), bins={bins}, color="{BLUE}", rwidth=0.94)',
        *finish_code(title, name, "Number of rows", "y"),
    ]


def box(frame, figure, request):
    """One small plot per column, because columns rarely share a scale."""
    names = number_columns(frame, request, 6)
    for ax, name in zip(figure.subplots(1, len(names), squeeze=False)[0], names):
        ax.boxplot(
            frame[name].dropna(), widths=0.3, medianprops={"color": BLUE, "linewidth": 2}
        )
        ax.set_xticks([1], [name])
        ax.grid(axis="y")
    title = request.title or "Spread of each column"
    figure.suptitle(title, x=0.02, ha="left", color="#191919")
    return [
        f"fig, axes = plt.subplots(1, {len(names)}, figsize=(10, 6), squeeze=False)",
        f"for ax, name in zip(axes[0], {names!r}):",
        f'    ax.boxplot(df[name].dropna(), widths=0.3, medianprops={{"color": "{BLUE}", "linewidth": 2}})',
        "    ax.set_xticks([1], [name])",
        '    ax.grid(axis="y")',
        f'fig.suptitle({title!r}, x=0.02, ha="left", color="#191919")',
    ]


def heatmap(frame, figure, request, half=False):
    # Seaborn takes a second to load, so only this chart waits for it.
    import seaborn as sns

    names = number_columns(frame, request, 20)
    if len(names) < 2:
        raise ValueError("Correlation needs at least two number columns.")
    corr = frame[names].corr()
    ax = figure.subplots()
    sns.heatmap(
        corr,
        mask=np.triu(np.ones_like(corr, dtype=bool)) if half else None,
        vmin=-1,
        vmax=1,
        cmap="RdBu_r",
        annot=True,
        fmt=".2f",
        linewidths=2,
        ax=ax,
    )
    title = request.title or "Correlation between columns"
    ax.set_title(title)
    mask = "mask=np.triu(np.ones_like(corr, dtype=bool)), " if half else ""
    return [
        f"corr = df[{names!r}].corr()",
        "fig, ax = plt.subplots(figsize=(10, 6))",
        f'sns.heatmap(corr, {mask}vmin=-1, vmax=1, cmap="RdBu_r", annot=True, fmt=".2f", linewidths=2, ax=ax)',
        f"ax.set_title({title!r})",
    ]


def correlation(frame, figure, request):
    return heatmap(frame, figure, request, half=True)


CHARTS = {
    f.__name__: f for f in (scatter, line, bar, histogram, box, heatmap, correlation)
}


@router.post("/generate", response_model=VisualizationResult)
def generate_chart(request: VisualizationRequest):
    """Draw a chart. Returns the picture and the code that draws it."""
    import matplotlib
    from matplotlib.figure import Figure

    matplotlib.rcParams.update(STYLE)
    with validation():
        draw = CHARTS.get(request.chart_type.lower())
        if draw is None:
            raise ValueError(
                f"There is no '{request.chart_type}' chart. Use one of: {', '.join(CHARTS)}."
            )
        path = data_path(request.dataset_path)
        frame = read_table(request.dataset_path)
        for name in (request.x_column, request.y_column, *(request.columns or ())):
            if name and name not in frame:
                raise ValueError(
                    f"There is no column called '{name}'. The columns are: {', '.join(frame)}."
                )
        figure = Figure(figsize=(10, 6))
        steps = draw(frame, figure, request)
        summary = in_numbers(frame, request)
        figure.tight_layout()
        picture = io.BytesIO()
        figure.savefig(picture, format="png", dpi=100, bbox_inches="tight")

    code = ["import matplotlib.pyplot as plt"]
    if any("np." in step for step in steps):
        code.append("import numpy as np")
    code.append("import pandas as pd")
    if any("sns." in step for step in steps):
        code.append("import seaborn as sns")
    code += [
        "",
        "plt.rcParams.update({",
        *(f'    "{name}": {value!r},' for name, value in STYLE.items()),
        "})",
        "df = " + READERS[path.suffix.lower()].format(repr(str(path))),
        *steps,
        "fig.tight_layout()",
        "plt.show()",
    ]
    return VisualizationResult(
        chart_type=request.chart_type,
        figure_base64=base64.b64encode(picture.getvalue()).decode(),
        python_code="\n".join(code),
        summary=summary,
    )


def in_numbers(frame, request):
    """What the chart shows, for an AI that can't see the picture or misreads it."""
    kind = request.chart_type.lower()
    if kind == "scatter":
        return links(frame, [(request.x_column, request.y_column)])
    if kind in ("heatmap", "correlation"):
        return links(frame, combinations(number_columns(frame, request, 20), 2))
    if kind in ("histogram", "box"):
        names = [request.x_column] if kind == "histogram" and request.x_column else None
        names = names or number_columns(frame, request, 1 if kind == "histogram" else 6)
        return "\n".join(spread(frame, name) for name in names)
    data, x, label, _ = grouped(frame, request)
    names = data.index.astype(str).str.slice(0, 40)
    if len(data) <= MOST_GROUPS:
        values = ", ".join(f"{name} {brief(value)}" for name, value in zip(names, data))
        return f"{label} by {x}: {values}."
    low, high = data.argmin(), data.argmax()
    return (
        f"{label} by {x}: {len(data):,} points from {names[0]} to {names[-1]}. "
        f"The first is {brief(data.iloc[0])}, the last {brief(data.iloc[-1])}, "
        f"the lowest {brief(data.iloc[low])} at {names[low]} "
        f"and the highest {brief(data.iloc[high])} at {names[high]}."
    )


def links(frame, pairs):
    """How closely pairs of columns move together, the closest first."""
    pairs = list(pairs)
    table = frame[list(dict.fromkeys(name for pair in pairs for name in pair))].copy()
    for name in table.select_dtypes(["datetime", "datetimetz"]):
        table[name] = table[name].astype("int64").where(table[name].notna())
    corr = table.corr().round(2) + 0  # Adding 0 turns -0 into 0.
    pairs.sort(key=lambda pair: -np.nan_to_num(abs(corr.loc[pair]), nan=-1))
    lines = [f"The 20 strongest of {len(pairs)} pairs:"] if len(pairs) > 20 else []
    for a, b in pairs[:20]:
        rows = count(int(table[[a, b]].notna().all(axis=1).sum()), "row")
        if np.isnan(corr.loc[a, b]):
            lines.append(f"{a} and {b}: {rows}. That is too little variety for a correlation.")
        else:
            lines.append(f"{a} and {b}: correlation {corr.loc[a, b]:.2f} over {rows}.")
    if not np.isnan(corr.loc[pairs[0]]):
        lines[-1] += (
            " 1 means that they rise together, -1 that one falls as the other rises, "
            "and 0 that there is no straight-line link."
        )
    return "\n".join(lines)


def spread(frame, name):
    found = frame[name].dropna()
    if not len(found):
        return f"{name}: no values."
    low, *quarters, high = map(brief, found.quantile([0, 0.25, 0.5, 0.75, 1]))
    return (
        f"{name}: {count(len(found), 'value')} from {low} to {high}. Their average is "
        f"{brief(found.mean())}, and a quarter are below {quarters[0]}, half below "
        f"{quarters[1]}, three quarters below {quarters[2]}."
    )


def brief(value):
    return format(float(value), ".0f" if abs(value) >= 1000 else ".4g")


def column(request, field):
    name = getattr(request, field)
    if not name:
        raise ValueError(f"A {request.chart_type} chart needs {field}.")
    return name


def need_numbers(frame, name):
    kind = frame[name].dtype
    if not pd.api.types.is_numeric_dtype(kind) or pd.api.types.is_bool_dtype(kind):
        raise ValueError(
            f"{name} holds text, not numbers. Choose a number column, or clean it with "
            "parse_numbers first."
        )


def number_columns(frame, request, most):
    if request.columns:
        for name in request.columns:
            need_numbers(frame, name)
        if len(request.columns) > most:
            raise ValueError(f"Choose up to {most} columns.")
        return list(dict.fromkeys(request.columns))
    names = frame.select_dtypes(include="number").columns.tolist()[:most]
    if not names:
        raise ValueError("This table has no number columns.")
    return names


def as_dates(frame, name):
    """Turn a text column that holds dates into dates. Returns the code that does so."""
    if frame[name].dtype != object or not holds_dates(frame[name].dropna().astype(str)):
        return []
    frame[name] = pd.to_datetime(frame[name], errors="coerce", format="mixed")
    return [
        f'df[{name!r}] = pd.to_datetime(df[{name!r}], errors="coerce", format="mixed")'
    ]


def grouped(frame, request):
    """One value for each value of X, what to call it, and the code that works it out."""
    x = column(request, "x_column")
    how = (request.options or {}).get("aggregate", "mean")
    if how not in COMBINE:
        raise ValueError(f"aggregate must be one of: {', '.join(COMBINE)}.")
    code = as_dates(frame, x)
    # Text keeps the order of the file, so months and sizes stay in theirs.
    group = f"df.groupby({x!r}, sort={frame[x].dtype != object})"
    groups = frame.groupby(x, sort=frame[x].dtype != object)
    if how == "count":
        return groups.size(), x, COMBINE[how], [*code, f"data = {group}.size()"]
    y = column(request, "y_column")
    if not pd.api.types.is_bool_dtype(frame[y].dtype):
        need_numbers(frame, y)
    data = getattr(groups[y], how)().dropna()
    if not len(data):
        raise ValueError(f"{x} and {y} have no rows where both are filled in.")
    label = f"{COMBINE[how]} of {y}" if frame[x].duplicated().any() else y
    return data, x, label, [*code, f"data = {group}[{y!r}].{how}().dropna()"]


def finish(ax, title, x_label, y_label, grid):
    ax.set_title(title)
    ax.set_xlabel(x_label)
    ax.set_ylabel(y_label)
    ax.grid(axis=grid)


def separate(ax, axis, values):
    """Write 20000 as 20,000. Smaller values stay plain, so years do too."""
    if abs(values).max() < 10_000:
        return []
    getattr(ax, axis + "axis").set_major_formatter("{x:,.10g}")
    return [f'ax.{axis}axis.set_major_formatter("{{x:,.10g}}")']


def finish_code(title, x_label, y_label, grid):
    return [
        f"ax.set_title({title!r})",
        f"ax.set_xlabel({x_label!r})",
        f"ax.set_ylabel({y_label!r})",
        f'ax.grid(axis="{grid}")',
    ]
