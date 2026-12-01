"""``python -m se2_vesper ...`` is the ``vesper`` command (the release zip's window shortcut runs it with pythonw)."""

import sys

from .cli import main

sys.exit(main())
