#!/bin/sh
# 下载 PaddleOCR PP-OCRv5 中文识别模型（检测/方向分类模型随 RapidOcrNet NuGet 包自带）
set -e
dir="$(cd "$(dirname "$0")/.." && pwd)/src/LolRank/models"
mkdir -p "$dir"
curl -sSL -o "$dir/ch_PP-OCRv5_rec_mobile.onnx" \
  https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx
echo "5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5  $dir/ch_PP-OCRv5_rec_mobile.onnx" | shasum -a 256 -c -
curl -sSL -o "$dir/ppocrv5_dict.txt" \
  https://raw.githubusercontent.com/PaddlePaddle/PaddleOCR/main/ppocr/utils/dict/ppocrv5_dict.txt
