"""Launch a byte-identical isolated oracle with a reproducible random seed.

No source rewriting, clock monkeypatching, I/O replacement or protocol hooks.
"""
import argparse
import asyncio
import importlib
from pathlib import Path
import random
import sys

parser = argparse.ArgumentParser()
parser.add_argument("--seed", type=int, required=True)
parser.add_argument("server", type=Path)
args, remaining = parser.parse_known_args()
server = args.server.resolve()
sys.dont_write_bytecode = True
sys.path.insert(0, str(server.parent))
sys.argv = [str(server)] + remaining
module = importlib.import_module(server.stem)
if Path(module.__file__).resolve() != server:
    raise RuntimeError("Oracle module resolved outside the isolated directory")
random.seed(args.seed)
asyncio.run(module.main())
