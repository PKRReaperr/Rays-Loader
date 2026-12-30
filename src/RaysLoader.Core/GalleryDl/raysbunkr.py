"""Bunkr extractors of gallery-dl with the current address of the service that signs links.

gallery-dl 1.32.23 asks a host that refuses every request. Only that exact address is
replaced, so a gallery-dl release that brings its own correction is left alone.
See https://codeberg.org/mikf/gallery-dl/issues/760
"""

from gallery_dl.extractor import bunkr

_REFUSED = "https://glb-apisign.cdn.cr"
_CURRENT = "https://sign-1sze5u7f.cdn.cr"


def _root_sign(extractor):
    root = getattr(extractor, "root_sign", None)
    return _CURRENT if root == _REFUSED else root


class BunkrAlbumExtractor(bunkr.BunkrAlbumExtractor):
    root_sign = _root_sign(bunkr.BunkrAlbumExtractor)


class BunkrMediaExtractor(bunkr.BunkrMediaExtractor):
    root_sign = _root_sign(bunkr.BunkrMediaExtractor)
