"""Cleaning steps for tables of text.

Every cell stays exactly as it was written unless a step changes it, so codes such as 00123 survive.
Each step takes the table, the columns it was given (or None) and its options, and returns the new
table with one sentence per column that changed.
"""

from decimal import Decimal
import inspect
import re
import warnings

import numpy as np
import pandas as pd

# The words pandas treats as missing. The lab uses the same list for its counts.
MISSING = """#N/A|#N/A N/A|#NA|-1.#IND|-1.#QNAN|-NaN|-nan|1.#IND|1.#QNAN|<NA>|N/A|NA|NULL|NaN|None|n/a|nan|null""".split(
    "|"
)
CURRENCY = (
    r"(?:[$€£¥₹₩₽₺₫₴₦฿]|Rs\.?|USD|EUR|GBP|INR|JPY|CNY|AUD|CAD|CHF|NZD|SGD|HKD|SEK|NOK|DKK|ZAR|BRL|MXN"
    r"|KRW|RUB|TRY|AED|SAR|PKR|BDT|LKR|NPR|IDR|MYR|THB|PHP|VND|PLN|CZK|HUF|ILS|EGP|NGN|KES)?"
)


def missing(column):
    return column.isin(MISSING) | (column.str.strip() == "")


def numbers(column):
    """The values of a number column, or None if it holds something else."""
    present = column[~missing(column)]
    parsed = pd.to_numeric(present, errors="coerce")
    parsed = parsed[np.isfinite(parsed)]
    return parsed if len(parsed) and len(parsed) >= 0.95 * len(present) else None


def number_text(value):
    return format(value, ".15g")


def cell_text(value):
    """An option's value as it should appear in a cell."""
    if value is None:
        return ""
    if isinstance(value, float):
        return number_text(value)
    if isinstance(value, (str, int)):
        return str(value)
    raise ValueError("Use text or a number as the value.")


def count(n, one, many=None):
    return f"{n:,} {one if n == 1 else many or one + 's'}"


def chosen(frame, columns, fits=None):
    """The named columns, or every column that fits when none are named."""
    if columns:
        return columns
    return [c for c in frame if fits is None or fits(frame[c])]


def share(name, value):
    if type(value) not in (int, float) or not 0 <= value <= 1:
        raise ValueError(f"{name} must be a number from 0 to 1.")
    return value


def one_of(name, value, allowed):
    if value not in allowed:
        raise ValueError(f"{name} must be one of: {', '.join(allowed)}.")
    return value


def required(columns):
    if not columns:
        raise ValueError("Name the columns this step is for.")
    return columns


# ── Missing values ───────────────────────────────────────────────────────────


def drop_missing_rows(frame, columns, *, threshold=0):
    share("threshold", threshold)
    gaps = pd.concat([missing(frame[c]) for c in chosen(frame, columns)], axis=1)
    return frame[gaps.mean(axis=1) <= threshold], []


def drop_missing_columns(frame, columns, *, threshold=0.5):
    share("threshold", threshold)
    gaps = {c: missing(frame[c]).mean() for c in chosen(frame, columns)}
    gone = [c for c, part in gaps.items() if part > threshold]
    return frame.drop(columns=gone), [
        f"{c}: {gaps[c]:.0%} of the values were missing" for c in gone
    ]


def drop_columns(frame, columns):
    return frame.drop(columns=required(columns)), []


def fill(frame, columns, value_for):
    """Fill the gaps in each column with the value that value_for returns for it."""
    frame, details = frame.copy(), []
    for name in columns:
        gaps = missing(frame[name])
        if not gaps.any():
            continue
        if gaps.all():
            details.append(f"{name}: has no values to work from")
            continue
        value = value_for(name, frame[name][~gaps])
        frame.loc[gaps, name] = value
        details.append(f"{name}: {count(int(gaps.sum()), 'gap')} filled with {value}")
    return frame, details


def fill_numbers(frame, columns, average):
    def value(name, present):
        found = numbers(present)
        if found is None:
            raise ValueError(
                f"{name} holds text, so it has no average. Use impute_mode, or parse_numbers first."
            )
        return number_text(average(found))

    return fill(
        frame, chosen(frame, columns, lambda c: numbers(c) is not None), value
    )


def impute_mean(frame, columns):
    return fill_numbers(frame, columns, lambda found: found.mean())


def impute_median(frame, columns):
    return fill_numbers(frame, columns, lambda found: found.median())


def impute_mode(frame, columns):
    return fill(frame, chosen(frame, columns), lambda _, present: present.mode()[0])


def impute_constant(frame, columns, *, value):
    frame, details, text = frame.copy(), [], cell_text(value)
    for name in chosen(frame, columns):
        gaps = missing(frame[name])
        if gaps.any():
            frame.loc[gaps, name] = text
            details.append(f"{name}: {count(int(gaps.sum()), 'gap')} filled with {text}")
    return frame, details


def fill_from_neighbour(frame, columns, above):
    frame, details = frame.copy(), []
    for name in chosen(frame, columns):
        gaps = missing(frame[name])
        known = frame[name].mask(gaps)
        with pd.option_context("future.no_silent_downcasting", True):
            filled = known.ffill() if above else known.bfill()
        done = gaps & filled.notna()
        frame[name] = frame[name].mask(done, filled)
        if done.any():
            where = "above" if above else "below"
            details.append(
                f"{name}: {count(int(done.sum()), 'gap')} filled from the row {where}"
            )
    return frame, details


def impute_forward_fill(frame, columns):
    return fill_from_neighbour(frame, columns, above=True)


def impute_backward_fill(frame, columns):
    return fill_from_neighbour(frame, columns, above=False)


# ── Outliers ─────────────────────────────────────────────────────────────────


def usual_ranges(frame, columns, threshold):
    """Per column: its numbers, and the range that is not unusual by the quartile rule."""
    if type(threshold) not in (int, float) or not 0 < threshold <= 100:
        raise ValueError("threshold must be a number above 0. 1.5 is usual.")
    for name in chosen(frame, columns, lambda c: numbers(c) is not None):
        found = numbers(frame[name])
        if found is None:
            raise ValueError(f"{name} holds text, so it has no outliers.")
        low, high = found.quantile([0.25, 0.75])
        reach = threshold * (high - low)
        if reach > 0:
            yield name, found, low - reach, high + reach


def remove_outliers(frame, columns, *, threshold=1.5):
    gone, details = set(), []
    for name, found, low, high in usual_ranges(frame, columns, threshold):
        out = found.index[(found < low) | (found > high)]
        gone.update(out)
        if len(out):
            details.append(
                f"{name}: {count(len(out), 'value')} outside {number_text(low)} to {number_text(high)}"
            )
    return frame.drop(index=list(gone)), details


def cap_outliers(frame, columns, *, threshold=1.5):
    result, details = frame.copy(), []
    for name, found, low, high in usual_ranges(frame, columns, threshold):
        for out, edge in ((found < low, low), (found > high, high)):
            result.loc[found.index[out], name] = number_text(edge)
        changed = int(((found < low) | (found > high)).sum())
        if changed:
            details.append(
                f"{name}: {count(changed, 'value')} moved to the edge of {number_text(low)} to {number_text(high)}"
            )
    return result, details


# ── Text ─────────────────────────────────────────────────────────────────────


def rewrite(frame, columns, change):
    """Apply change to the values that aren't missing, once per distinct value."""
    frame, details = frame.copy(), []
    for name in columns:
        present = frame[name][~missing(frame[name])]
        new = {value: change(value) for value in present.unique()}
        after = present.map(new)
        changed = int((after != present).sum())
        frame.loc[present.index, name] = after
        if changed:
            some = [f"'{a[:40]}' to '{b[:40]}'" for a, b in new.items() if a != b][:3]
            details.append(
                f"{name}: {count(changed, 'value')} changed, such as {', '.join(some)}"
            )
    return frame, details


def trim_whitespace(frame, columns):
    return rewrite(frame, chosen(frame, columns), str.strip)


def normalize_whitespace(frame, columns):
    return rewrite(frame, chosen(frame, columns), lambda v: " ".join(v.split()))


def normalize_case(frame, columns, *, style="common"):
    """Write each value one way: its most common spelling, or all in one letter case."""
    one_of("style", style, ("common", "lower", "upper", "title"))
    columns = chosen(frame, columns, lambda c: numbers(c) is None)
    if style != "common":
        return rewrite(frame, columns, getattr(str, style))
    details = []
    for name in columns:
        words = frame[name][~missing(frame[name])].str.strip()
        tally = words.value_counts().rename_axis("word").reset_index(name="n")
        tally["plain"] = tally["word"].map(lambda w: w.isupper() or w.islower())
        tally = tally.sort_values(["n", "plain", "word"], ascending=[False, True, True])
        tally["key"] = tally["word"].str.lower()
        usual = tally.drop_duplicates("key").set_index("key")["word"].to_dict()
        frame, done = rewrite(
            frame,
            [name],
            lambda v: v.replace(v.strip(), usual[v.strip().lower()]),
        )
        details += done
    return frame, details


def replace_values(frame, columns, *, find, replace_with):
    find, replace_with = cell_text(find), cell_text(replace_with)
    return rewrite(
        frame, required(columns), lambda v: replace_with if v == find else v
    )


# ── Types ────────────────────────────────────────────────────────────────────


def parse_number(text, decimal):
    """'$1,200.50' as '1200.50', or None if it isn't a number."""
    group = "," if decimal == "." else "."
    found = re.fullmatch(
        rf"(\()?\s*([+-]?)\s*{CURRENCY}\s*([+-]?)\s*"
        rf"(\d{{1,3}}(?:[{group}'\s]\d{{2,3}})*[{group}'\s]\d{{3}}|\d+)?"
        rf"(?:\{decimal}(\d*))?([eE][+-]?\d+)?\s*(%)?\s*{CURRENCY}\s*(\))?",
        text.strip().replace("\u2212", "-"),
    )
    if not found:
        return None
    opening, sign, inner, whole, part, power, percent, closing = found.groups()
    if not (whole or part) or bool(opening) != bool(closing) or (sign and inner):
        return None
    minus = "-" if (sign or inner) == "-" or opening else ""
    plain = minus + (re.sub(r"\D", "", whole or "") or "0")
    plain += (f".{part}" if part else "") + (power or "")
    return format(Decimal(plain) / 100, "f") if percent else plain


def parse_numbers(frame, columns, *, decimal="."):
    one_of("decimal", decimal, (".", ","))
    frame, details = frame.copy(), []

    def holds_amounts(column):
        first = column[~missing(column)].head(200)
        read = sum(parse_number(v, decimal) is not None for v in first)
        return numbers(first) is None and read >= 0.95 * len(first) > 0

    for name in chosen(frame, columns, holds_amounts):
        present = frame[name][~missing(frame[name])]
        known = {v: parse_number(v, decimal) for v in present.unique()}
        bad = present[present.map(lambda v: known[v] is None)]
        frame.loc[present.index, name] = present.map(lambda v: known[v] or "")
        if len(bad):
            was = "value wasn't a number and is", "values weren't numbers and are"
            details.append(
                f"{name}: {count(len(bad), *was)} now empty, such as '{bad.iloc[0][:40]}'"
            )
    return frame, details


def looks_like_date(text):
    # pandas reads "12" as the 12th of this month.
    return len(text) >= 6 and any(c.isdigit() for c in text)


# 03/04/2025 is the 3rd of April or the 4th of March.
DAY_AND_MONTH = re.compile(r"\s*(\d{1,2})([/.-])(\d{1,2})\2(?:\d{4}|\d{2})\b")


def day_order(present, day_first):
    """Says if the day comes first, and how a date that fits both ways was read.

    A number over 12 can only be a day, so one such date settles how the rest of the column is written.
    """
    found = [m for m in map(DAY_AND_MONTH.match, present.unique()) if m]
    pairs = [(m.string, int(m[1]), int(m[3])) for m in found]
    days, months = any(a > 12 for _, a, _ in pairs), any(b > 12 for _, _, b in pairs)
    why = ""
    if days and months:
        why = ". This column has dates written both ways, so check them"
    elif days or months:
        day_first, why = days, ", as other dates in this column are written"
    unclear = next((text for text, a, b in pairs if a != b and max(a, b) <= 12), None)
    if unclear is None:
        return day_first, []
    order = "day" if day_first else "month"
    return day_first, [f"'{unclear.strip()[:40]}' was read with the {order} first{why}"]


def read_dates(present, day_first):
    likely = present[present.map(looks_like_date)]
    with warnings.catch_warnings():
        # Dates in several time zones come back one by one, which is what we want.
        warnings.simplefilter("ignore", FutureWarning)
        dates = pd.to_datetime(
            likely, errors="coerce", dayfirst=day_first, format="mixed"
        )
    return dates.dropna()


def holds_dates(column, day_first=False):
    first = column[~missing(column)].head(200)
    return (
        numbers(first) is None
        and len(read_dates(first, day_first)) >= 0.95 * len(first) > 0
    )


def normalize_date_time(frame, columns, *, day_first=False):
    if type(day_first) is not bool:
        raise ValueError("day_first must be true or false.")

    def written(date):
        date = pd.Timestamp(date)
        if date.tzinfo is None and date == date.normalize():
            return date.strftime("%Y-%m-%d")
        return date.isoformat(sep=" ")

    frame, details = frame.copy(), []
    for name in chosen(frame, columns, lambda c: holds_dates(c, day_first)):
        present = frame[name][~missing(frame[name])]
        order, how = day_order(present, day_first)
        dates = read_dates(present, order)
        frame.loc[dates.index, name] = dates.map(written).astype(object)
        odd = present.drop(dates.index)
        if len(odd):
            was = "value isn't a date and was", "values aren't dates and were"
            details.append(
                f"{name}: {count(len(odd), *was)} left as it is, such as '{odd.iloc[0][:40]}'"
            )
        details += [f"{name}: {line}" for line in how]
    return frame, details


# ── Rows ─────────────────────────────────────────────────────────────────────


def remove_duplicates(frame, columns, *, keep="first"):
    one_of("keep", keep, ("first", "last"))
    return frame[~frame.duplicated(subset=columns or None, keep=keep)], []


STEPS = {
    step.__name__: step
    for step in (
        drop_missing_rows,
        drop_missing_columns,
        drop_columns,
        impute_mean,
        impute_median,
        impute_mode,
        impute_constant,
        impute_forward_fill,
        impute_backward_fill,
        remove_outliers,
        cap_outliers,
        trim_whitespace,
        normalize_whitespace,
        normalize_case,
        replace_values,
        parse_numbers,
        normalize_date_time,
        remove_duplicates,
    )
}


def run(frame, operation, columns, options):
    """Run one step. Returns the new table and what changed."""
    step = STEPS.get(operation)
    if step is None:
        raise ValueError(
            f"There is no cleaning step called '{operation}'. The steps are: {', '.join(STEPS)}."
        )
    for name in columns or ():
        if name not in frame:
            raise ValueError(
                f"There is no column called '{name}'. The columns are: {', '.join(frame)}."
            )
    allowed = {
        name: option
        for name, option in inspect.signature(step).parameters.items()
        if option.kind is option.KEYWORD_ONLY
    }
    for name in options:
        if name not in allowed:
            raise ValueError(
                f"{operation} has no option '{name}'."
                + (f" Its options are: {', '.join(allowed)}." if allowed else "")
            )
    for name, option in allowed.items():
        if option.default is option.empty and name not in options:
            raise ValueError(f"{operation} needs the option '{name}'.")

    after, details = step(frame, list(dict.fromkeys(columns or ())), **options)
    if not len(after):
        raise ValueError(f"{operation} would remove every row, so nothing was saved.")
    if after.shape[1] < 2:
        raise ValueError("Keep at least two columns.")
    before = frame.loc[after.index, after.columns]
    return after, {
        "operation": operation,
        "rows_removed": len(frame) - len(after),
        "columns_removed": [c for c in frame if c not in after],
        "cells_changed": int((before != after).to_numpy().sum()),
        "details": details,
    }
