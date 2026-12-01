"""Reader/writer for the VRage3 binary archive format (*.vrb) used by Space Engineers 2."""

from .archive import ArchiveError, is_archive, read_archive, write_archive
from .codec import Boxed, CodecError, Lst, Name, Obj, Pairs, Raw, TypeRef
from .document import Document, decode, load
from .typemodel import TypeModel

__all__ = [
    "ArchiveError", "Boxed", "CodecError", "Document", "Lst", "Name", "Obj", "Pairs", "Raw", "TypeModel",
    "TypeRef", "decode", "is_archive", "load", "read_archive", "write_archive",
]
