#!/usr/bin/env python3
"""Fail if the Jellyboost OpenAPI spec is not a backwards-compatible superset of the upstream one.

Usage: openapi-compat.py BASE_OPENAPI.json HEAD_OPENAPI.json

BASE is the spec generated from the upstream tag, HEAD the spec generated from this tree.
Additions are allowed (new paths, operations, schemas, properties, optional parameters, enum values,
response codes). Removing or changing anything that exists in BASE is reported and exits with status 1.
Documentation-only keys (description, summary, examples, ...) are ignored.
"""
import json
import sys

IGNORED_KEYS = {"description", "summary", "example", "examples", "externalDocs", "deprecated", "title", "tags"}
HTTP_METHODS = {"get", "put", "post", "delete", "options", "head", "patch", "trace"}


def _is_ignored(key):
    return key in IGNORED_KEYS or key.startswith("x-")


def _normalize(node):
    """Upstream's own openapi-diff workaround: allOf and oneOf wrappers are treated alike."""
    if isinstance(node, dict):
        return {("oneOf" if k == "allOf" else k): _normalize(v) for k, v in node.items()}
    if isinstance(node, list):
        return [_normalize(v) for v in node]
    return node


def _list_key(item):
    if isinstance(item, dict) and "name" in item and "in" in item:
        return (item["in"], item["name"])
    return None


def _compare(base, head, path, out):
    """Report every place where `base` is not contained in `head`."""
    if isinstance(base, dict):
        if not isinstance(head, dict):
            out.append(f"{path}: changed from object to {type(head).__name__}")
            return
        if "properties" in base or "properties" in head:
            _compare_required(base, head, path, out)
        for key, value in base.items():
            if _is_ignored(key) or key == "required" and "properties" in base:
                continue
            if key not in head:
                out.append(f"{path}/{key}: removed")
            else:
                _compare(value, head[key], f"{path}/{key}", out)
        return
    if isinstance(base, list):
        if not isinstance(head, list):
            out.append(f"{path}: changed from array to {type(head).__name__}")
            return
        if base and all(_list_key(i) for i in base):
            head_by_key = {_list_key(i): i for i in head if _list_key(i)}
            for item in base:
                k = _list_key(item)
                label = f"{path}[{k[0]}:{k[1]}]"
                if k not in head_by_key:
                    out.append(f"{label}: parameter removed")
                else:
                    _compare(item, head_by_key[k], label, out)
            base_keys = {_list_key(i) for i in base}
            for k, item in head_by_key.items():
                if k not in base_keys and item.get("required") is True:
                    out.append(f"{path}[{k[0]}:{k[1]}]: new required parameter")
            return
        if base and all(isinstance(i, dict) for i in base):
            # oneOf/anyOf/allOf style lists: every base entry must still exist in head
            for i, item in enumerate(base):
                if not any(_contains(item, h) for h in head):
                    out.append(f"{path}[{i}]: entry removed or changed")
            return
        # scalar lists (enum, type arrays, security): base values must all remain
        for item in base:
            if item not in head:
                out.append(f"{path}: value {json.dumps(item)} removed")
        return
    if base != head:
        out.append(f"{path}: changed from {json.dumps(base)} to {json.dumps(head)}")


def _contains(base, head):
    found = []
    _compare(base, head, "", found)
    return not found


def _compare_required(base, head, path, out):
    base_req = set(base.get("required", []))
    head_req = set(head.get("required", []))
    base_props = set(base.get("properties", {}))
    for name in sorted(base_req - head_req):
        out.append(f"{path}/required: '{name}' no longer required")
    for name in sorted((head_req - base_req) & base_props):
        out.append(f"{path}/required: '{name}' became required")


def find_breaking_changes(base, head):
    """Return a list of human readable incompatibilities (empty when head is a compatible superset)."""
    base, head = _normalize(base), _normalize(head)
    out = []

    base_paths, head_paths = base.get("paths", {}), head.get("paths", {})
    for p, base_item in base_paths.items():
        if p not in head_paths:
            out.append(f"paths {p}: path removed")
            continue
        head_item = head_paths[p]
        for method, base_op in base_item.items():
            if method not in HTTP_METHODS:
                continue  # path-level keys (parameters, servers): not compared
            loc = f"paths {p} {method.upper()}"
            if method not in head_item:
                out.append(f"{loc}: operation removed")
                continue
            head_op = head_item[method]
            _compare(base_op, head_op, loc, out)
            if "requestBody" not in base_op and head_op.get("requestBody", {}).get("required") is True:
                out.append(f"{loc}: request body became required")

    base_schemas = base.get("components", {}).get("schemas", {})
    head_schemas = head.get("components", {}).get("schemas", {})
    for name, schema in base_schemas.items():
        if name not in head_schemas:
            out.append(f"components schema {name}: schema removed")
        else:
            _compare(schema, head_schemas[name], f"components schema {name}", out)

    for section in ("securitySchemes", "parameters", "requestBodies", "responses"):
        for name, value in base.get("components", {}).get(section, {}).items():
            hv = head.get("components", {}).get(section, {})
            if name not in hv:
                out.append(f"components {section} {name}: removed")
            else:
                _compare(value, hv[name], f"components {section} {name}", out)
    return out


def main(argv):
    if len(argv) != 3:
        print(__doc__, file=sys.stderr)
        return 2
    with open(argv[1], encoding="utf-8-sig") as f:
        base = json.load(f)
    with open(argv[2], encoding="utf-8-sig") as f:
        head = json.load(f)
    problems = find_breaking_changes(base, head)
    if problems:
        print(f"OpenAPI incompatibilities ({len(problems)}):")
        for p in problems:
            print(f"  - {p}")
        return 1
    print("OpenAPI spec is backwards compatible (additions only).")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
