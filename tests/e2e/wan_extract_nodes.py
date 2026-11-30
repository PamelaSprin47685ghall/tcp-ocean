#!/usr/bin/env python3
"""Extract two named proxy nodes into a new private JSON file.

PyYAML is required. An optional relay rewrites only the selected node's server
and port; TLS identity and all other node properties remain unchanged.
"""
import argparse
import copy
import ipaddress
import json
import os
from pathlib import Path
import stat

import yaml


def private_directory(path):
    info = path.lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.geteuid() or info.st_mode & 0o077:
        raise ValueError("output parent must be an owned private directory")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", type=Path, default=Path.home() / "public/clash")
    parser.add_argument("--node-a", required=True)
    parser.add_argument("--node-b", required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--relay-a", type=int, metavar="PORT")
    parser.add_argument("--relay-b", type=int, metavar="PORT")
    args = parser.parse_args()
    try:
        private_directory(args.output.parent)
        with args.config.open(encoding="utf-8") as stream:
            config = yaml.safe_load(stream)
        if not isinstance(config, dict) or not isinstance(config.get("proxies"), list):
            raise ValueError("invalid proxy configuration")
        nodes = {}
        for side, name, port in (("A", args.node_a, args.relay_a), ("B", args.node_b, args.relay_b)):
            matches = [node for node in config["proxies"] if isinstance(node, dict) and node.get("name") == name]
            if len(matches) != 1:
                raise ValueError("each node name must identify exactly one proxy")
            node = copy.deepcopy(matches[0])
            if not isinstance(node.get("server"), str) or type(node.get("port")) is not int or not 1 <= node["port"] <= 65535:
                raise ValueError("invalid node endpoint")
            if port is not None:
                if not 1 <= port <= 65535:
                    raise ValueError("relay port out of range")
                node["server"] = str(ipaddress.ip_address("127.0.0.1"))
                node["port"] = port
            nodes[side] = node
        if nodes["A"] == nodes["B"]:
            raise ValueError("the two resulting nodes must differ")
        data = json.dumps(nodes, ensure_ascii=False).encode("utf-8") + b"\n"
        fd = os.open(args.output, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
        try:
            with os.fdopen(fd, "wb") as stream:
                stream.write(data)
        except BaseException:
            args.output.unlink(missing_ok=True)
            raise
    except (OSError, ValueError, yaml.YAMLError):
        parser.exit(2, "node extraction failed; check input, private output directory, and destination\n")


if __name__ == "__main__":
    main()
