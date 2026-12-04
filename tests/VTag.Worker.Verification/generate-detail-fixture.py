"""Build the synthetic crop model with the Python onnx package."""
from pathlib import Path

import onnx
from onnx import TensorProto, helper

anchors = [(32, 32, 64, 64), (32, 32, 64, 64), (32, 17, 44, 26)]
count = len(anchors)
shape = [1, 84, count]
base = [0.0] * (84 * count)
delta = [0.0] * len(base)
for i, box in enumerate(anchors):
    base[i : 4 * count : count] = box

# The top-left red channel encodes the class independently of measured body color.
base[(4 + 2) * count + 1] = 0.92
base[4 * count + 2] = 0.90
delta[(4 + 3) * count] = 0.92
delta[(4 + 2) * count + 1] = -0.92
graph = helper.make_graph(
    [
        helper.make_node("Flatten", ["images"], ["flat"], axis=0),
        helper.make_node("Gather", ["flat", "index"], ["marker"], axis=1),
        helper.make_node("Mul", ["marker", "delta"], ["shift"]),
        helper.make_node("Add", ["base", "shift"], ["output"]),
    ],
    "synthetic-detail-crop",
    [helper.make_tensor_value_info("images", TensorProto.FLOAT, [1, 3, 64, 64])],
    [helper.make_tensor_value_info("output", TensorProto.FLOAT, shape)],
    [
        helper.make_tensor("index", TensorProto.INT64, [], [0]),
        helper.make_tensor("base", TensorProto.FLOAT, shape, base),
        helper.make_tensor("delta", TensorProto.FLOAT, shape, delta),
    ],
)
model = helper.make_model(graph, ir_version=8, opset_imports=[helper.make_opsetid("", 13)])
onnx.checker.check_model(model, full_check=True)
onnx.save(model, Path(__file__).with_name("detail-crop.onnx"))
