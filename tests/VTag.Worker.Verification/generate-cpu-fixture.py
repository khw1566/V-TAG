"""Recreate the synthetic CPU integration model with the Python onnx package."""
from pathlib import Path

import onnx
from onnx import TensorProto, helper


anchors = [
    (10, 16, 12, 12, 0, 0.70),
    (16, 8, 6, 6, 2, 0.65),
    (24, 8, 6, 6, 7, 0.30),
    (8, 8, 6, 6, 1, 0.299),
]
count = len(anchors)
shape = [1, 84, count]
base = [0.0] * (84 * count)
delta = [0.0] * len(base)
for i, (x, y, width, height, class_id, score) in enumerate(anchors):
    base[i:4 * count:count] = [x, y, width, height]
    base[(4 + class_id) * count + i] = score
delta[0] = 12.0  # The person moves right when the input frame turns red.

graph = helper.make_graph(
    [
        helper.make_node("Flatten", ["images"], ["flat"], axis=0),
        helper.make_node("Gather", ["flat", "pixel_index"], ["pixel"], axis=1),
        helper.make_node("Mul", ["pixel", "delta"], ["shift"]),
        helper.make_node("Add", ["base", "shift"], ["output"]),
    ],
    "cpu-crossing",
    [helper.make_tensor_value_info("images", TensorProto.FLOAT, [1, 3, 32, 32])],
    [helper.make_tensor_value_info("output", TensorProto.FLOAT, shape)],
    [
        helper.make_tensor("pixel_index", TensorProto.INT64, [], [0]),
        helper.make_tensor("base", TensorProto.FLOAT, shape, base),
        helper.make_tensor("delta", TensorProto.FLOAT, shape, delta),
    ],
)
model = helper.make_model(graph, ir_version=8, opset_imports=[helper.make_opsetid("", 13)])
onnx.checker.check_model(model, full_check=True)
onnx.save(model, Path(__file__).with_name("cpu-crossing.onnx"))
