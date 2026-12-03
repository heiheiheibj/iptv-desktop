# LiveCaption 第三方组件清单

| 组件 | 类型 | 版本/来源 | 许可证 | 证据文件 |
|---|---|---|---|---|
| NAudio | NuGet 库（P1 引入） | 2.2.1（已验证兼容 net8.0-windows） | MIT | `licenses/NAudio-MIT.txt` |
| whisper.cpp | 原生库 | revision `197887742188b0ca0368e350b6815e57a80e1375`，v1.9.6 | MIT | `licenses/whisper-cpp-MIT.txt` |
| Whisper 模型（ggml 转换） | 模型 | `ggerganov/whisper.cpp` Q5/Q8 | MIT | `licenses/whisper-models-MIT.txt` |
| llama.cpp | 原生库 | master ZIP，SHA256 `1D768B2CE264183C09469648E609FA7F04DE33B15EF17B9BDC71BF383E64BD08` | MIT | `licenses/llama-cpp-MIT.txt` |
| Hy-MT3-1.8B GGUF | 模型 | `tencent/Hy-MT3-1.8B-GGUF` | Apache-2.0 | `licenses/Hy-MT3-Apache-2.0.txt` |
| LibVLCSharp / VLC | 现有播放器依赖 | 3.10.2 / 3.0.24 | 由现有工程许可证覆盖 | 随原工程 |
| VC++ Runtime / CUDA | 系统运行库 | 按构建选择 | 微软/NVIDIA 再分发条款 | P6 发布前核对 |

注意：代码许可证与模型许可证分开核对；发布前必须把实际随包版本和许可证文本逐项复核。
