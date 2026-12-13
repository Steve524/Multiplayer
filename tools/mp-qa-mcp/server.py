#!/usr/bin/env python3
"""Executable stdio entrypoint for the Multiplayer QA MCP server."""

from __future__ import annotations

import sys
from pathlib import Path

# Ensure tools/mp-qa-mcp is on sys.path regardless of working directory.
_ROOT = Path(__file__).resolve().parent
if str(_ROOT) not in sys.path:
    sys.path.insert(0, str(_ROOT))

from mp_qa.mcp_server import MpQaMcpServer, serve_stdio  # noqa: E402


def main() -> None:
    serve_stdio(MpQaMcpServer(default_repo_dir=_ROOT.parents[1]))


if __name__ == "__main__":
    main()
