"""Check required distributions in the currently isolated Python profile."""
import sys
from importlib.metadata import distributions

from packaging.requirements import Requirement
from packaging.specifiers import SpecifierSet
from packaging.utils import canonicalize_name

installed = {}
for dist in distributions():
    metadata = dist.metadata
    installed[canonicalize_name(metadata["Name"])] = metadata
errors = []
for name, dist in installed.items():
    python_spec = dist.get("Requires-Python")
    if python_spec and not SpecifierSet(python_spec).contains(".".join(map(str, sys.version_info[:3]))):
        errors.append(f"{name} requires Python {python_spec}")
    for text in dist.get_all("Requires-Dist", []):
        req = Requirement(text)
        if req.marker and not req.marker.evaluate({"extra": ""}):
            continue
        dependency = installed.get(canonicalize_name(req.name))
        if dependency is None or not req.specifier.contains(dependency["Version"], prereleases=True):
            errors.append(f"{name} requires {req}")
if not installed or errors:
    raise SystemExit("\n".join(errors[:12]) or "No distributions found")
sys.stderr.write("LAB_PACKAGES_OK")
