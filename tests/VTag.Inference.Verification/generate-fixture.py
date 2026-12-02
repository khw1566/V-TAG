"""Regenerate the small synthetic fixture with the Python onnx package."""
from pathlib import Path

import onnx
from onnx import TensorProto, helper


# Each column is [cx, cy, width, height, winning COCO class, score].
anchors = [
    (8, 16, 8, 8, 0, 0.70),
    (8, 16, 8, 8, 0, 0.65),
    (1, 9, 4, 4, 0, 0.30),
    (8, 16, 8, 8, 2, 0.0),  # Score is the first unpadded red pixel × 0.65.
    (24, 20, 4, 4, 7, 0.299),
    (24, 20, 4, 4, 16, 0.9),
    (24, 20, -4, 4, 3, 0.8),
    (24, 3, 4, 4, 3, 0.8),  # Entirely inside the letterbox padding.
]
count = len(anchors)
shape = [1, 84, count]
baseline = [0.0] * (84 * count)
weight = [0.0] * len(baseline)
for index, (x, y, width, height, class_id, score) in enumerate(anchors):
    baseline[index:4 * count:count] = [x, y, width, height]
    baseline[(4 + class_id) * count + index] = score
baseline[4 * count + 5] = 0.8  # The stronger non-target class must win this anchor.
weight[(4 + 2) * count + 3] = 0.65

graph = helper.make_graph(
    [
        helper.make_node("Flatten", ["images"], ["flat"], axis=0),
        helper.make_node("Gather", ["flat", "pixel_index"], ["pixel"], axis=1),
        helper.make_node("Mul", ["pixel", "weight"], ["delta"]),
        helper.make_node("Add", ["baseline", "delta"], ["output"]),
    ],
    "synthetic-detector",
    [helper.make_tensor_value_info("images", TensorProto.FLOAT, [1, 3, 32, 32])],
    [helper.make_tensor_value_info("output", TensorProto.FLOAT, shape)],
    [
        helper.make_tensor("pixel_index", TensorProto.INT64, [], [8 * 32]),
        helper.make_tensor("baseline", TensorProto.FLOAT, shape, baseline),
        helper.make_tensor("weight", TensorProto.FLOAT, shape, weight),
    ],
)
model = helper.make_model(graph, ir_version=8, opset_imports=[helper.make_opsetid("", 13)])
onnx.checker.check_model(model, full_check=True)
onnx.save(model, Path(__file__).with_name("synthetic-detector.onnx"))
