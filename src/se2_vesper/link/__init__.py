"""Vesper Link: the live connection to the running game through the SE2 Vesper plugin (see ``SE2Vesper/``)."""

from .client import LinkClient, LinkError, NotConnected

__all__ = ["LinkClient", "LinkError", "NotConnected"]
