"""Adapt the official YOLOX-Nano ONNX graph to V-TAG's raw COCO output."""

import hashlib
from pathlib import Path
import sys

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper


def convert(source: Path, destination: Path) -> None:
    expected_hash = "c789161ed43c8269fcd4e67c67eeeb4e80c622da2eb296a20bc6007bd18a0b7d"
    if hashlib.sha256(source.read_bytes()).hexdigest() != expected_hash:
        raise ValueError("Expected the original YOLOX-Nano ONNX from release 0.1.1rc0.")
    model = onnx.load(source)
    graph = model.graph
    prefix = "vtag_yolox_"

    def port(name):
        return prefix + name

    def constant(name, value):
        graph.initializer.append(numpy_helper.from_array(value, port(name)))

    for node in graph.node:
        for index, input_name in enumerate(node.input):
            if input_name == "images":
                node.input[index] = port("bgr255")

    grid_parts, strides = [], []
    for stride in (8, 16, 32):
        side = 416 // stride
        y, x = np.indices((side, side), dtype=np.float32)
        grid_parts.append(np.stack((x, y), axis=-1).reshape(-1, 2))
        strides.append(np.full((side * side, 1), stride, dtype=np.float32))
    constant("channels", np.array([2, 1, 0], dtype=np.int64))
    constant("pixel_scale", np.array(255, dtype=np.float32))
    constant("grid", np.concatenate(grid_parts)[None])
    constant("strides", np.concatenate(strides)[None])

    rgb_to_bgr = helper.make_node("Gather", ["images", port("channels")], [port("bgr")], axis=1)
    denormalize = helper.make_node("Mul", [port("bgr"), port("pixel_scale")], [port("bgr255")])
    graph.node.insert(0, denormalize)
    graph.node.insert(0, rgb_to_bgr)

    graph.node.extend([
        helper.make_node("Split", ["output"], [port("xy"), port("wh"), port("objectness"), port("class")],
                         axis=2, split=[2, 2, 1, 80]),
        helper.make_node("Add", [port("xy"), port("grid")], [port("grid_xy")]),
        helper.make_node("Mul", [port("grid_xy"), port("strides")], [port("center")]),
        helper.make_node("Exp", [port("wh")], [port("exp_wh")]),
        helper.make_node("Mul", [port("exp_wh"), port("strides")], [port("size")]),
        helper.make_node("Mul", [port("objectness"), port("class")], [port("scores")]),
        helper.make_node("Concat", [port("center"), port("size"), port("scores")], [port("rows")], axis=2),
        helper.make_node("Transpose", [port("rows")], [port("detections")], perm=[0, 2, 1]),
    ])
    del graph.output[:]
    graph.output.append(helper.make_tensor_value_info(port("detections"), TensorProto.FLOAT, [1, 84, 3549]))
    model.doc_string = (
        "YOLOX-Nano 0.1.1rc0 by Megvii. V-TAG adapts RGB input scaling and decodes "
        "the YOLOX head into pixel boxes and COCO scores. Original weights are unchanged."
    )
    onnx.checker.check_model(model)
    onnx.save(model, destination)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: python adapt_yolox.py upstream.onnx yolox-nano-vtag.onnx")
    convert(Path(sys.argv[1]), Path(sys.argv[2]))
