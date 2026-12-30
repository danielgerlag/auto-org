"""Opens the HTTP requests that carry configured credentials, without following redirects."""
from __future__ import annotations

import io
from typing import Any
from urllib.error import HTTPError
from urllib.request import HTTPRedirectHandler, Request, build_opener


class _RefuseRedirects(HTTPRedirectHandler):
    def http_error_302(self, req: Request, fp: Any, code: int, msg: str, headers: Any) -> Any:
        # Callers put the body of a failed response in their error, and a redirect's body usually repeats its address,
        # which can be a signed URL.
        fp.close()
        reason = "redirects are not followed"
        raise HTTPError(req.full_url, code, reason, headers, io.BytesIO(reason.encode()))

    http_error_301 = http_error_303 = http_error_307 = http_error_308 = http_error_302


def open_no_redirect(request: Request, timeout: float) -> Any:
    """`urlopen`, but a redirect raises `HTTPError`. `urlopen` would send every header, `Authorization` included, to the
    server the redirect names, and turn a POST into a GET."""
    return build_opener(_RefuseRedirects).open(request, timeout=timeout)
