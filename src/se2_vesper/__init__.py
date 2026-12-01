"""SE2 Vesper: a ship AI companion for Space Engineers 2 (ship setup in blueprints and saves, the live game, Vesper)."""

from importlib.metadata import PackageNotFoundError, version

try:
    __version__ = version("se2-vesper")
except PackageNotFoundError:  # run from a source tree that was never installed
    __version__ = "0.0.0"
