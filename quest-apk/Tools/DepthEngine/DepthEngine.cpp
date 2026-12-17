#define ABP_DEPTH_EXPORTS 1
#include "DepthEngine.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#if defined(_WIN32)
  #ifndef WIN32_LEAN_AND_MEAN
    #define WIN32_LEAN_AND_MEAN
  #endif
  #include <windows.h>
#else
  #include <dlfcn.h>
  #include <unistd.h>
  #if defined(__ANDROID__)
    #include <android/log.h>
    #include <jni.h>
    #include <sys/resource.h>
    #include <sys/syscall.h>
  #endif
#endif

#include "litert/c/litert_common.h"
#include "litert/c/litert_compiled_model.h"
#include "litert/c/litert_environment.h"
#include "litert/c/litert_model.h"
#include "litert/c/litert_opaque_options.h"
#include "litert/c/litert_options.h"
#include "litert/c/litert_tensor_buffer.h"

namespace {

double now_ms() {
    using clk = std::chrono::steady_clock;
    return std::chrono::duration<double, std::milli>(clk::now().time_since_epoch()).count();
}

void log_info(const char* fmt, ...) {
#if defined(__ANDROID__)
    va_list args;
    va_start(args, fmt);
    __android_log_vprint(ANDROID_LOG_INFO, "ABPlayerDepth", fmt, args);
    va_end(args);
#else
    (void)fmt;
#endif
}

void log_err(const char* fmt, ...) {
#if defined(__ANDROID__)
    va_list args;
    va_start(args, fmt);
    __android_log_vprint(ANDROID_LOG_ERROR, "ABPlayerDepth", fmt, args);
    va_end(args);
#else
    (void)fmt;
#endif
}

void copy_cstr(char* dst, int32_t cap, const std::string& src) {
    if (!dst || cap <= 0) return;
    const size_t n = std::min<size_t>(static_cast<size_t>(cap - 1), src.size());
    if (n > 0) std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

inline uint16_t unit_float_to_fp16(float f) {
    if (!std::isfinite(f) || f <= 0.0f) return 0u;
    if (f >= 1.0f) return 0x3C00u;
    uint32_t bits = 0;
    std::memcpy(&bits, &f, sizeof(bits));
    const uint32_t exp = (bits >> 23) & 0xFFu;
    const uint32_t mant = bits & 0x7FFFFFu;
    if (exp < 113u) return 0u; // Flush tiny subnormals (< 2^-14) cleanly to 0.0
    uint32_t h_exp = exp - 112u;
    uint32_t h_mant = (mant + 0x1000u) >> 13;
    if (h_mant >= 0x400u) {
        h_exp++;
        h_mant = 0u;
    }
    if (h_exp >= 15u) return 0x3C00u;
    return static_cast<uint16_t>((h_exp << 10) | h_mant);
}

std::string escape_toml_str(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 8);
    for (char c : s) {
        if (c == '\\' || c == '"') out.push_back('\\');
        if (c == '\r' || c == '\n') continue;
        out.push_back(c);
    }
    return out;
}

std::mutex& litert_init_mutex() {
    // Intentionally immortal so a detached worker unwinding during process exit never hits a destroyed mutex.
    static auto* s_init_mu = new std::mutex();
    return *s_init_mu;
}

// Dynamically loaded LiteRT 2.4.1 C API table (works identically on Android ARM64 & Windows x86_64).
struct LiteRtApi {
    bool loaded = false;
    std::string load_error;
    std::string detected_lib_dir;

    decltype(&LiteRtGetStatusString) GetStatusString = nullptr;
    decltype(&LiteRtCreateEnvironment) CreateEnvironment = nullptr;
    decltype(&LiteRtDestroyEnvironment) DestroyEnvironment = nullptr;
    decltype(&LiteRtCreateModelFromFile) CreateModelFromFile = nullptr;
    decltype(&LiteRtCreateModelFromFd) CreateModelFromFd = nullptr;
    decltype(&LiteRtDestroyModel) DestroyModel = nullptr;
    decltype(&LiteRtCreateOptions) CreateOptions = nullptr;
    decltype(&LiteRtDestroyOptions) DestroyOptions = nullptr;
    decltype(&LiteRtSetOptionsHardwareAccelerators) SetOptionsHardwareAccelerators = nullptr;
    decltype(&LiteRtCreateOpaqueOptions) CreateOpaqueOptions = nullptr;
    decltype(&LiteRtDestroyOpaqueOptions) DestroyOpaqueOptions = nullptr;
    decltype(&LiteRtAddOpaqueOptions) AddOpaqueOptions = nullptr;
    decltype(&LiteRtCreateCompiledModel) CreateCompiledModel = nullptr;
    decltype(&LiteRtDestroyCompiledModel) DestroyCompiledModel = nullptr;
    decltype(&LiteRtCompiledModelIsNonCpuFullyAccelerated) IsNonCpuFullyAccelerated = nullptr;
    decltype(&LiteRtGetModelSignature) GetModelSignature = nullptr;
    decltype(&LiteRtGetSignatureInputTensorByIndex) GetSignatureInputTensorByIndex = nullptr;
    decltype(&LiteRtGetSignatureOutputTensorByIndex) GetSignatureOutputTensorByIndex = nullptr;
    decltype(&LiteRtGetRankedTensorType) GetRankedTensorType = nullptr;
    decltype(&LiteRtGetCompiledModelInputBufferRequirements) GetInputBufReq = nullptr;
    decltype(&LiteRtGetCompiledModelOutputBufferRequirements) GetOutputBufReq = nullptr;
    decltype(&LiteRtCreateManagedTensorBufferFromRequirements) CreateManagedTensorBuffer = nullptr;
    decltype(&LiteRtDestroyTensorBuffer) DestroyTensorBuffer = nullptr;
    decltype(&LiteRtGetTensorBufferPackedSize) GetTensorBufferPackedSize = nullptr;
    decltype(&LiteRtLockTensorBuffer) LockTensorBuffer = nullptr;
    decltype(&LiteRtUnlockTensorBuffer) UnlockTensorBuffer = nullptr;
    decltype(&LiteRtRunCompiledModel) RunCompiledModel = nullptr;

    std::string status_str(LiteRtStatus st) const {
        if (GetStatusString) return GetStatusString(st);
        return "status=" + std::to_string(static_cast<int>(st));
    }

    static const LiteRtApi& instance() {
        static auto* s_mu = new std::mutex();
        static auto* s_api = new LiteRtApi();
        std::lock_guard<std::mutex> lock(*s_mu);
        if (!s_api->loaded && s_api->load_error.empty()) {
            s_api->init();
        }
        return *s_api;
    }

private:
    void init() {
#if defined(_WIN32)
        HMODULE mod = nullptr;
        // First look beside this DLL (Assets/Plugins/x86_64/libLiteRt.dll).
        HMODULE self_mod = nullptr;
        if (GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(&LiteRtApi::instance), &self_mod)) {
            wchar_t path[MAX_PATH * 2]{};
            DWORD len = GetModuleFileNameW(self_mod, path, MAX_PATH * 2);
            if (len > 0) {
                std::wstring dir(path, len);
                size_t slash = dir.find_last_of(L"\\/");
                if (slash != std::wstring::npos) {
                    dir.resize(slash + 1);
                    std::wstring candidate = dir + L"libLiteRt.dll";
                    mod = LoadLibraryW(candidate.c_str());
                    if (mod) {
                        int utf8_len = WideCharToMultiByte(CP_UTF8, 0, dir.c_str(), -1, nullptr, 0, nullptr, nullptr);
                        if (utf8_len > 1) {
                            detected_lib_dir.resize(static_cast<size_t>(utf8_len - 1));
                            WideCharToMultiByte(CP_UTF8, 0, dir.c_str(), -1, detected_lib_dir.data(), utf8_len, nullptr, nullptr);
                        }
                    }
                }
            }
        }
        if (!mod) mod = LoadLibraryW(L"libLiteRt.dll");
        if (!mod) {
            load_error = "Failed to load libLiteRt.dll (WinError=" + std::to_string(GetLastError()) + ")";
            return;
        }
        auto resolve = [&](const char* name) -> void* {
            return reinterpret_cast<void*>(GetProcAddress(mod, name));
        };
#else
        void* mod = dlopen("libLiteRt.so", RTLD_NOW | RTLD_LOCAL);
        if (!mod) {
            const char* e = dlerror();
            load_error = std::string("Failed to dlopen libLiteRt.so: ") + (e ? e : "unknown");
            return;
        }
        auto resolve = [&](const char* name) -> void* { return dlsym(mod, name); };
#endif

#define LOAD_SYM(field, sym)                                                                 \
    do {                                                                                     \
        field = reinterpret_cast<decltype(field)>(resolve(#sym));                            \
        if (!field) {                                                                        \
            load_error = std::string("Missing LiteRT symbol: ") + #sym;                      \
            return;                                                                          \
        }                                                                                    \
    } while (0)

        // Optional on some builds
        GetStatusString = reinterpret_cast<decltype(GetStatusString)>(resolve("LiteRtGetStatusString"));
        DestroyOpaqueOptions = reinterpret_cast<decltype(DestroyOpaqueOptions)>(resolve("LiteRtDestroyOpaqueOptions"));
        LOAD_SYM(CreateEnvironment, LiteRtCreateEnvironment);
        LOAD_SYM(DestroyEnvironment, LiteRtDestroyEnvironment);
        LOAD_SYM(CreateModelFromFile, LiteRtCreateModelFromFile);
        LOAD_SYM(CreateModelFromFd, LiteRtCreateModelFromFd);
        LOAD_SYM(DestroyModel, LiteRtDestroyModel);
        LOAD_SYM(CreateOptions, LiteRtCreateOptions);
        LOAD_SYM(DestroyOptions, LiteRtDestroyOptions);
        LOAD_SYM(SetOptionsHardwareAccelerators, LiteRtSetOptionsHardwareAccelerators);
        LOAD_SYM(CreateOpaqueOptions, LiteRtCreateOpaqueOptions);
        LOAD_SYM(AddOpaqueOptions, LiteRtAddOpaqueOptions);
        LOAD_SYM(CreateCompiledModel, LiteRtCreateCompiledModel);
        LOAD_SYM(DestroyCompiledModel, LiteRtDestroyCompiledModel);
        LOAD_SYM(IsNonCpuFullyAccelerated, LiteRtCompiledModelIsNonCpuFullyAccelerated);
        LOAD_SYM(GetModelSignature, LiteRtGetModelSignature);
        LOAD_SYM(GetSignatureInputTensorByIndex, LiteRtGetSignatureInputTensorByIndex);
        LOAD_SYM(GetSignatureOutputTensorByIndex, LiteRtGetSignatureOutputTensorByIndex);
        LOAD_SYM(GetRankedTensorType, LiteRtGetRankedTensorType);
        LOAD_SYM(GetInputBufReq, LiteRtGetCompiledModelInputBufferRequirements);
        LOAD_SYM(GetOutputBufReq, LiteRtGetCompiledModelOutputBufferRequirements);
        LOAD_SYM(CreateManagedTensorBuffer, LiteRtCreateManagedTensorBufferFromRequirements);
        LOAD_SYM(DestroyTensorBuffer, LiteRtDestroyTensorBuffer);
        LOAD_SYM(GetTensorBufferPackedSize, LiteRtGetTensorBufferPackedSize);
        LOAD_SYM(LockTensorBuffer, LiteRtLockTensorBuffer);
        LOAD_SYM(UnlockTensorBuffer, LiteRtUnlockTensorBuffer);
        LOAD_SYM(RunCompiledModel, LiteRtRunCompiledModel);
#undef LOAD_SYM

#if !defined(_WIN32)
        Dl_info info{};
        if (dladdr(reinterpret_cast<void*>(CreateEnvironment), &info) && info.dli_fname) {
            std::string p(info.dli_fname);
            size_t slash = p.find_last_of('/');
            if (slash != std::string::npos) detected_lib_dir = p.substr(0, slash);
        }
#endif
        loaded = true;
    }
};

struct LiteRtSession {
    LiteRtEnvironment env = nullptr;
    LiteRtModel model = nullptr;
    LiteRtOptions opts = nullptr;
    LiteRtCompiledModel compiled = nullptr;
    LiteRtTensorBuffer in_buf = nullptr;
    LiteRtTensorBuffer out_buf = nullptr;
    int32_t in_h = 0;
    int32_t in_w = 0;
    int32_t out_h = 0;
    int32_t out_w = 0;
    bool using_gpu = false;
    bool fully_gpu = false;
    float init_ms = 0.0f;
    std::string backend_name = "None";
    std::vector<float> quantile_scratch;
    bool has_prev_anchor = false;
    int32_t anchor_w = 0;
    int32_t anchor_h = 0;
    std::vector<uint8_t> prev_anchor_rgb;
    std::vector<float> prev_anchor_depth;
    std::vector<float> anchor_deltas_scratch;

    void reset_temporal_anchor() {
        has_prev_anchor = false;
    }

    ~LiteRtSession() { destroy(); }

    void destroy() {
        const auto& api = LiteRtApi::instance();
        if (!api.loaded) return;
        if (in_buf) { api.DestroyTensorBuffer(in_buf); in_buf = nullptr; }
        if (out_buf) { api.DestroyTensorBuffer(out_buf); out_buf = nullptr; }
        if (compiled) { api.DestroyCompiledModel(compiled); compiled = nullptr; }
        if (opts) { api.DestroyOptions(opts); opts = nullptr; }
        if (model) { api.DestroyModel(model); model = nullptr; }
        if (env) { api.DestroyEnvironment(env); env = nullptr; }
    }

    bool init(
        const std::string& model_path,
        int32_t fd,
        int64_t fd_offset,
        int64_t fd_length,
        const std::string& runtime_lib_dir,
        const std::string& cache_dir,
        const std::string& cache_key,
        bool want_gpu,
        bool gpu_priority_low,
        int32_t kernel_batch_size,
        std::string& out_error) {
        const auto& api = LiteRtApi::instance();
        if (!api.loaded) {
            out_error = api.load_error.empty() ? "LiteRT runtime not loaded" : api.load_error;
            return false;
        }

        double t0 = now_ms();
        std::string lib_dir = !runtime_lib_dir.empty() ? runtime_lib_dir : api.detected_lib_dir;
        LiteRtEnvOption env_opts[2]{};
        int num_env_opts = 0;
        if (want_gpu) {
            if (!lib_dir.empty()) {
                env_opts[num_env_opts].tag = kLiteRtEnvOptionTagRuntimeLibraryDir;
                env_opts[num_env_opts].value.type = kLiteRtAnyTypeString;
                env_opts[num_env_opts].value.str_value = lib_dir.c_str();
                num_env_opts++;
            }
        } else {
            // Avoid auto-registering/loading libLiteRtClGlAccelerator.so on CPU-only inference.
            env_opts[num_env_opts].tag = kLiteRtEnvOptionTagAutoRegisterAccelerators;
            env_opts[num_env_opts].value.type = kLiteRtAnyTypeInt;
            env_opts[num_env_opts].value.int_value = static_cast<int64_t>(kLiteRtHwAcceleratorCpu);
            num_env_opts++;
        }
        LiteRtStatus st = api.CreateEnvironment(num_env_opts, num_env_opts ? env_opts : nullptr, &env);
        if (st != kLiteRtStatusOk) {
            out_error = "LiteRtCreateEnvironment failed: " + api.status_str(st);
            destroy();
            return false;
        }

        if (fd >= 0 && fd_offset >= 0 && fd_length > 0) {
            st = api.CreateModelFromFd(env, fd, static_cast<size_t>(fd_offset), static_cast<size_t>(fd_length), &model);
        } else {
            st = api.CreateModelFromFile(env, model_path.c_str(), &model);
        }
        if (st != kLiteRtStatusOk) {
            out_error = "LiteRtCreateModel failed: " + api.status_str(st);
            destroy();
            return false;
        }

        auto try_compile = [&](bool enable_gpu) -> bool {
            if (compiled) { api.DestroyCompiledModel(compiled); compiled = nullptr; }
            if (opts) { api.DestroyOptions(opts); opts = nullptr; }
            st = api.CreateOptions(&opts);
            if (st != kLiteRtStatusOk) return false;

            // Request strict GPU-only when GPU is requested so a missing/broken OpenCL
            // accelerator cannot silently fall back to 100% CPU under a misleading GPU label.
            LiteRtHwAcceleratorSet accel = enable_gpu
                ? kLiteRtHwAcceleratorGpu
                : kLiteRtHwAcceleratorCpu;
            st = api.SetOptionsHardwareAccelerators(opts, accel);
            if (st != kLiteRtStatusOk) return false;

            const int32_t cpu_threads = std::clamp(kernel_batch_size > 0 ? kernel_batch_size : 3, 1, 6);
            if (enable_gpu) {
                std::string toml;
                toml += "precision = 1\n";  // FP16
                if (gpu_priority_low) toml += "priority = 1\n";  // kLiteRtGpuPriorityLow
                if (kernel_batch_size > 0) {
                    toml += "kernel_batch_size = " + std::to_string(kernel_batch_size) + "\n";
                }
                if (!cache_dir.empty() && !cache_key.empty()) {
                    toml += "serialization_dir = \"" + escape_toml_str(cache_dir) + "\"\n";
                    toml += "model_cache_key = \"" + escape_toml_str(cache_key) + "\"\n";
                    toml += "serialize_program_cache = true\n";
                }
                char* payload = static_cast<char*>(std::malloc(toml.size() + 1));
                if (payload) {
                    std::memcpy(payload, toml.c_str(), toml.size() + 1);
                    LiteRtOpaqueOptions opaque = nullptr;
                    if (api.CreateOpaqueOptions("gpu_options", payload, std::free, &opaque) == kLiteRtStatusOk) {
                        if (api.AddOpaqueOptions(opts, opaque) != kLiteRtStatusOk && api.DestroyOpaqueOptions) {
                            api.DestroyOpaqueOptions(opaque);
                        }
                    } else {
                        std::free(payload);
                    }
                }
            } else {
                // LiteRT 2.4.1 CPU XNNPACK thread-pool configuration via "cpu_options" TOML.
                std::string toml = "num_threads = " + std::to_string(cpu_threads) + "\n";
                char* payload = static_cast<char*>(std::malloc(toml.size() + 1));
                if (payload) {
                    std::memcpy(payload, toml.c_str(), toml.size() + 1);
                    LiteRtOpaqueOptions opaque = nullptr;
                    if (api.CreateOpaqueOptions("cpu_options", payload, std::free, &opaque) == kLiteRtStatusOk) {
                        if (api.AddOpaqueOptions(opts, opaque) != kLiteRtStatusOk && api.DestroyOpaqueOptions) {
                            api.DestroyOpaqueOptions(opaque);
                        }
                    } else {
                        std::free(payload);
                    }
                }
            }

            st = api.CreateCompiledModel(env, model, opts, &compiled);
            if (st != kLiteRtStatusOk) {
                compiled = nullptr;
                return false;
            }
            bool full_non_cpu = false;
            api.IsNonCpuFullyAccelerated(compiled, &full_non_cpu);
            using_gpu = enable_gpu && full_non_cpu;
            fully_gpu = full_non_cpu;
            bool opencl_loaded = false;
#if !defined(_WIN32)
            if (using_gpu) {
                void* cl_h = dlopen("libOpenCL.so", RTLD_NOW | RTLD_NOLOAD);
                if (!cl_h) cl_h = dlopen("libOpenCL-pixel.so", RTLD_NOW | RTLD_NOLOAD);
                if (!cl_h) cl_h = dlopen("libOpenCL-car.so", RTLD_NOW | RTLD_NOLOAD);
                if (cl_h) {
                    opencl_loaded = true;
                    dlclose(cl_h);
                }
            }
#endif
            if (using_gpu) {
                backend_name = opencl_loaded ? "LiteRT_GPU_OpenCL_FP16" : "LiteRT_GPU_OpenGL_FP16";
            } else {
                backend_name = "LiteRT_CPU_XNNPACK_" + std::to_string(cpu_threads) + "T";
            }
            return !enable_gpu || full_non_cpu;
        };

        bool ok = false;
        if (want_gpu) {
            ok = try_compile(true);
            if (!ok) {
                log_err("LiteRT GPU compilation failed (%s), falling back to CPU XNNPACK", api.status_str(st).c_str());
                ok = try_compile(false);
            }
        } else {
            ok = try_compile(false);
        }
        if (!ok) {
            out_error = "LiteRtCreateCompiledModel failed: " + api.status_str(st);
            destroy();
            return false;
        }

        LiteRtSignature sig = nullptr;
        st = api.GetModelSignature(model, 0, &sig);
        if (st != kLiteRtStatusOk) {
            out_error = "LiteRtGetModelSignature failed";
            destroy();
            return false;
        }

        LiteRtTensor in_t = nullptr, out_t = nullptr;
        if (api.GetSignatureInputTensorByIndex(sig, 0, &in_t) != kLiteRtStatusOk ||
            api.GetSignatureOutputTensorByIndex(sig, 0, &out_t) != kLiteRtStatusOk) {
            out_error = "Failed to inspect model input/output tensors";
            destroy();
            return false;
        }

        LiteRtRankedTensorType in_rt{}, out_rt{};
        if (api.GetRankedTensorType(in_t, &in_rt) != kLiteRtStatusOk ||
            api.GetRankedTensorType(out_t, &out_rt) != kLiteRtStatusOk) {
            out_error = "Model input/output tensors are not ranked";
            destroy();
            return false;
        }
        if (in_rt.element_type != kLiteRtElementTypeFloat32 || out_rt.element_type != kLiteRtElementTypeFloat32) {
            out_error = "Expected float32 input and output tensors";
            destroy();
            return false;
        }
        if (in_rt.layout.rank != 4 || in_rt.layout.dimensions[0] != 1 || in_rt.layout.dimensions[3] != 3 ||
            in_rt.layout.dimensions[1] <= 0 || in_rt.layout.dimensions[2] <= 0) {
            out_error = "Expected static NHWC [1,H,W,3] input tensor";
            destroy();
            return false;
        }
        in_h = in_rt.layout.dimensions[1];
        in_w = in_rt.layout.dimensions[2];

        if (out_rt.layout.rank == 4) {
            if (out_rt.layout.dimensions[0] != 1 || out_rt.layout.dimensions[3] != 1 ||
                out_rt.layout.dimensions[1] <= 0 || out_rt.layout.dimensions[2] <= 0) {
                out_error = "Expected static NHWC [1,H,W,1] output tensor";
                destroy();
                return false;
            }
            out_h = out_rt.layout.dimensions[1];
            out_w = out_rt.layout.dimensions[2];
        } else if (out_rt.layout.rank == 3) {
            if (out_rt.layout.dimensions[0] != 1 ||
                out_rt.layout.dimensions[1] <= 0 || out_rt.layout.dimensions[2] <= 0) {
                out_error = "Expected static [1,H,W] output tensor";
                destroy();
                return false;
            }
            out_h = out_rt.layout.dimensions[1];
            out_w = out_rt.layout.dimensions[2];
        } else {
            out_error = "Unexpected output tensor rank";
            destroy();
            return false;
        }

        LiteRtTensorBufferRequirements in_req = nullptr, out_req = nullptr;
        if (api.GetInputBufReq(compiled, 0, 0, &in_req) != kLiteRtStatusOk ||
            api.GetOutputBufReq(compiled, 0, 0, &out_req) != kLiteRtStatusOk ||
            api.CreateManagedTensorBuffer(env, &in_rt, in_req, &in_buf) != kLiteRtStatusOk ||
            api.CreateManagedTensorBuffer(env, &out_rt, out_req, &out_buf) != kLiteRtStatusOk) {
            out_error = "Failed to allocate LiteRT managed tensor buffers";
            destroy();
            return false;
        }

        init_ms = static_cast<float>(now_ms() - t0);
        log_info("LiteRT initialized: backend=%s full_gpu=%d in=%dx%d out=%dx%d init=%.1fms",
                 backend_name.c_str(), fully_gpu ? 1 : 0, in_w, in_h, out_w, out_h, init_ms);
        return true;
    }

    // Runs one inference and writes normalized [0,1] uint16 R16 depth into out_r16.
    bool infer_rgba_to_r16(
        const uint8_t* rgba,
        int32_t flip_y,
        bool& has_prev_stats,
        float& ema_lo,
        float& ema_hi,
        float prev_luma_grid[12],
        bool& has_prev_grid,
        std::vector<uint16_t>& out_r16,
        AbpDepthResultMeta& meta,
        std::string& err) {
        const auto& api = LiteRtApi::instance();
        const int32_t W = in_w;
        const int32_t H = in_h;
        const size_t n_px = static_cast<size_t>(W) * static_cast<size_t>(H);

        // 1. Copy RGBA8 -> float32 [0,1] RGB directly into locked input buffer & compute RGB std + 4x3 cut grid.
        void* in_ptr = nullptr;
        size_t in_bytes = 0;
        if (api.GetTensorBufferPackedSize(in_buf, &in_bytes) != kLiteRtStatusOk ||
            in_bytes < n_px * 3 * sizeof(float) ||
            api.LockTensorBuffer(in_buf, &in_ptr, kLiteRtTensorBufferLockModeWrite) != kLiteRtStatusOk) {
            err = "Failed to lock LiteRT input buffer";
            return false;
        }

        float* dst = static_cast<float*>(in_ptr);
        const float inv255 = 1.0f / 255.0f;
        double sum_rgb = 0.0;
        double sum_rgb2 = 0.0;
        for (int32_t y = 0; y < H; ++y) {
            const int32_t src_y = flip_y ? (H - 1 - y) : y;
            const uint8_t* srow = rgba + static_cast<size_t>(src_y) * static_cast<size_t>(W) * 4u;
            float* drow = dst + static_cast<size_t>(y) * static_cast<size_t>(W) * 3u;
            for (int32_t x = 0; x < W; ++x) {
                const float r = srow[x * 4 + 0] * inv255;
                const float g = srow[x * 4 + 1] * inv255;
                const float b = srow[x * 4 + 2] * inv255;
                drow[x * 3 + 0] = r;
                drow[x * 3 + 1] = g;
                drow[x * 3 + 2] = b;
                // Subsample every 4th pixel for cheap exact-enough RGB std (dark-frame gate)
                if ((x & 3) == 0 && (y & 3) == 0) {
                    sum_rgb += r + g + b;
                    sum_rgb2 += r * r + g * g + b * b;
                }
            }
        }
        // 4x3 sparse global luma grid for scene-cut detection
        float cur_grid[12];
        for (int gy = 0; gy < 3; ++gy) {
            int sy = std::min(H - 1, ((gy * 2 + 1) * H) / 6);
            int src_y = flip_y ? (H - 1 - sy) : sy;
            const uint8_t* srow = rgba + static_cast<size_t>(src_y) * static_cast<size_t>(W) * 4u;
            for (int gx = 0; gx < 4; ++gx) {
                int sx = std::min(W - 1, ((gx * 2 + 1) * W) / 8);
                float r = srow[sx * 4 + 0] * inv255;
                float g = srow[sx * 4 + 1] * inv255;
                float b = srow[sx * 4 + 2] * inv255;
                cur_grid[gy * 4 + gx] = 0.299f * r + 0.587f * g + 0.114f * b;
            }
        }
        api.UnlockTensorBuffer(in_buf);

        bool scene_cut = !has_prev_grid;
        if (has_prev_grid) {
            float mad = 0.0f;
            for (int i = 0; i < 12; ++i) mad += std::fabs(cur_grid[i] - prev_luma_grid[i]);
            mad *= (1.0f / 12.0f);
            if (mad > 0.18f) scene_cut = true;
        }
        std::memcpy(prev_luma_grid, cur_grid, sizeof(cur_grid));
        has_prev_grid = true;

        const double n_sub = static_cast<double>(((W + 3) / 4) * ((H + 3) / 4) * 3);
        const double rgb_mean = sum_rgb / std::max(1.0, n_sub);
        const double rgb_var = std::max(0.0, (sum_rgb2 / std::max(1.0, n_sub)) - rgb_mean * rgb_mean);
        const float rgb_std = static_cast<float>(std::sqrt(rgb_var));

        // 2. Run LiteRT compiled model and lock output (forces GPU completion on this worker thread).
        double t0 = now_ms();
        LiteRtTensorBuffer ins[1] = {in_buf};
        LiteRtTensorBuffer outs[1] = {out_buf};
        LiteRtStatus st = api.RunCompiledModel(compiled, 0, 1, ins, 1, outs);
        if (st != kLiteRtStatusOk) {
            err = "LiteRtRunCompiledModel failed: " + api.status_str(st);
            return false;
        }

        void* out_ptr = nullptr;
        size_t out_bytes = 0;
        const size_t out_n = static_cast<size_t>(out_w) * static_cast<size_t>(out_h);
        if (api.GetTensorBufferPackedSize(out_buf, &out_bytes) != kLiteRtStatusOk ||
            out_bytes < out_n * sizeof(float) ||
            api.LockTensorBuffer(out_buf, &out_ptr, kLiteRtTensorBufferLockModeRead) != kLiteRtStatusOk) {
            err = "Failed to lock LiteRT output buffer";
            return false;
        }
        const float infer_ms = static_cast<float>(now_ms() - t0);

        // 3. Robust scale-invariant quantile statistics (p5/p50/p95) + smooth range EMA + dark-frame gate.
        const float* raw = static_cast<const float*>(out_ptr);
        float d_min = 1e30f;
        float d_max = -1e30f;
        quantile_scratch.clear();
        quantile_scratch.reserve(out_n);
        for (size_t i = 0; i < out_n; ++i) {
            float v = raw[i];
            if (!std::isfinite(v)) continue;
            if (v < d_min) d_min = v;
            if (v > d_max) d_max = v;
            quantile_scratch.push_back(v);
        }
        const size_t finite_n = quantile_scratch.size();

        out_r16.resize(out_n);
        float conf = 0.0f;
        if (finite_n < out_n / 2) {
            api.UnlockTensorBuffer(out_buf);
            has_prev_anchor = false;
            std::fill(out_r16.begin(), out_r16.end(), static_cast<uint16_t>(32768));
            meta.raw_min = 0.0f;
            meta.raw_max = 0.0f;
            meta.confidence = 0.0f;
            meta.scene_cut = 1;
            meta.inference_ms = infer_ms;
            meta.width = out_w;
            meta.height = out_h;
            return true;
        }

        const size_t idx5 = std::min(finite_n - 1, (finite_n * 5u) / 100u);
        const size_t idx50 = std::min(finite_n - 1, finite_n / 2u);
        const size_t idx95 = std::min(finite_n - 1, (finite_n * 95u) / 100u);
        std::nth_element(quantile_scratch.begin(), quantile_scratch.begin() + static_cast<ptrdiff_t>(idx5), quantile_scratch.end());
        const float p5 = quantile_scratch[idx5];
        std::nth_element(quantile_scratch.begin() + static_cast<ptrdiff_t>(idx5), quantile_scratch.begin() + static_cast<ptrdiff_t>(idx50), quantile_scratch.end());
        const float p50 = quantile_scratch[idx50];
        std::nth_element(quantile_scratch.begin() + static_cast<ptrdiff_t>(idx50), quantile_scratch.begin() + static_cast<ptrdiff_t>(idx95), quantile_scratch.end());
        const float p95 = quantile_scratch[idx95];

        const float lo = p5;
        const float hi = p95;
        const float raw_span = std::max(0.0f, hi - lo);
        const float rel_span = raw_span / std::max(std::fabs(p50), 1e-4f);

        const float rgb_conf = std::clamp((rgb_std - 0.015f) / 0.055f, 0.0f, 1.0f);
        // Scale-invariant confidence: works uniformly across ZipDepth (~0.01..0.15) and DAV2-S (~1.5..6.0).
        const float span_conf = std::clamp((rel_span - 0.05f) / 0.45f, 0.0f, 1.0f);
        const float abs_span_ok = std::clamp((raw_span - 0.0015f) / 0.006f, 0.0f, 1.0f);
        conf = rgb_conf * span_conf * abs_span_ok;

        if (scene_cut || !has_prev_stats || conf < 0.05f) {
            ema_lo = lo;
            ema_hi = hi;
            has_prev_stats = (conf >= 0.05f);
            has_prev_anchor = false;
        } else {
            // Smooth dynamic range across consecutive video frames to prevent global depth pumping.
            ema_lo = ema_lo * 0.90f + lo * 0.10f;
            ema_hi = ema_hi * 0.90f + hi * 0.10f;
        }

        const float use_lo = ema_lo;
        const float use_span = std::max(ema_hi - ema_lo, 1e-5f);
        const float inv_span = 1.0f / use_span;

        // Unbiased static-pixel median shift-lock (shift-only, zero 3D contrast decay):
        // Prevents moving foreground objects (hands/cards) from pumping the global depth offset
        // of stationary text, subtitles, and static background boxes.
        float static_shift = 0.0f;
        const bool can_anchor = (out_w == W && out_h == H && W >= 16 && H >= 16);
        const int32_t aw = W / 4;
        const int32_t ah = H / 4;
        if (can_anchor && !scene_cut && has_prev_anchor && conf >= 0.15f &&
            anchor_w == aw && anchor_h == ah) {
            anchor_deltas_scratch.clear();
            anchor_deltas_scratch.reserve(static_cast<size_t>(aw) * static_cast<size_t>(ah));
            for (int32_t ay = 0; ay < ah; ++ay) {
                const int32_t y = ay * 4;
                const int32_t src_y = flip_y ? (H - 1 - y) : y;
                const uint8_t* rgb_row = rgba + static_cast<size_t>(src_y) * static_cast<size_t>(W) * 4u;
                const float* d_row = raw + static_cast<size_t>(y) * static_cast<size_t>(out_w);
                const size_t row_off = static_cast<size_t>(ay) * static_cast<size_t>(aw);
                for (int32_t ax = 0; ax < aw; ++ax) {
                    const int32_t x = ax * 4;
                    const size_t aidx = row_off + static_cast<size_t>(ax);
                    const uint8_t* prgb = prev_anchor_rgb.data() + aidx * 3u;
                    const int dr = static_cast<int>(rgb_row[x * 4 + 0]) - static_cast<int>(prgb[0]);
                    const int dg = static_cast<int>(rgb_row[x * 4 + 1]) - static_cast<int>(prgb[1]);
                    const int db = static_cast<int>(rgb_row[x * 4 + 2]) - static_cast<int>(prgb[2]);
                    // RMS RGB diff < 0.025  <=>  dr^2 + dg^2 + db^2 < 3 * (0.025 * 255)^2 ~= 122
                    if (dr * dr + dg * dg + db * db < 122) {
                        const float v = d_row[x];
                        const float norm = std::isfinite(v) ? std::clamp((v - use_lo) * inv_span, 0.0f, 1.0f) : 0.5f;
                        const float gated = 0.5f + (norm - 0.5f) * conf;
                        anchor_deltas_scratch.push_back(prev_anchor_depth[aidx] - gated);
                    }
                }
            }
            if (anchor_deltas_scratch.size() >= 350u) {
                const size_t mid = anchor_deltas_scratch.size() / 2u;
                std::nth_element(
                    anchor_deltas_scratch.begin(),
                    anchor_deltas_scratch.begin() + static_cast<ptrdiff_t>(mid),
                    anchor_deltas_scratch.end());
                const float delta_med = std::clamp(anchor_deltas_scratch[mid], -0.10f, 0.10f);
                static_shift = 0.80f * delta_med;
            }
        }

        for (int32_t y = 0; y < out_h; ++y) {
            const int32_t dst_y = flip_y ? (out_h - 1 - y) : y;
            const float* srow = raw + static_cast<size_t>(y) * static_cast<size_t>(out_w);
            uint16_t* drow = out_r16.data() + static_cast<size_t>(dst_y) * static_cast<size_t>(out_w);
            for (int32_t x = 0; x < out_w; ++x) {
                float v = srow[x];
                float norm = std::isfinite(v) ? std::clamp((v - use_lo) * inv_span, 0.0f, 1.0f) : 0.5f;
                float gated = std::clamp(0.5f + (norm - 0.5f) * conf + static_shift, 0.0f, 1.0f);
                int q = static_cast<int>(gated * 65535.0f + 0.5f);
                drow[x] = static_cast<uint16_t>(std::clamp(q, 0, 65535));
            }
        }

        if (can_anchor && conf >= 0.05f) {
            const size_t acount = static_cast<size_t>(aw) * static_cast<size_t>(ah);
            prev_anchor_rgb.resize(acount * 3u);
            prev_anchor_depth.resize(acount);
            anchor_w = aw;
            anchor_h = ah;
            for (int32_t ay = 0; ay < ah; ++ay) {
                const int32_t y = ay * 4;
                const int32_t src_y = flip_y ? (H - 1 - y) : y;
                const uint8_t* rgb_row = rgba + static_cast<size_t>(src_y) * static_cast<size_t>(W) * 4u;
                const float* d_row = raw + static_cast<size_t>(y) * static_cast<size_t>(out_w);
                const size_t row_off = static_cast<size_t>(ay) * static_cast<size_t>(aw);
                for (int32_t ax = 0; ax < aw; ++ax) {
                    const int32_t x = ax * 4;
                    const size_t aidx = row_off + static_cast<size_t>(ax);
                    uint8_t* dst_rgb = prev_anchor_rgb.data() + aidx * 3u;
                    dst_rgb[0] = rgb_row[x * 4 + 0];
                    dst_rgb[1] = rgb_row[x * 4 + 1];
                    dst_rgb[2] = rgb_row[x * 4 + 2];
                    const float v = d_row[x];
                    const float norm = std::isfinite(v) ? std::clamp((v - use_lo) * inv_span, 0.0f, 1.0f) : 0.5f;
                    prev_anchor_depth[aidx] = std::clamp(0.5f + (norm - 0.5f) * conf + static_shift, 0.0f, 1.0f);
                }
            }
            has_prev_anchor = true;
        } else {
            has_prev_anchor = false;
        }
        api.UnlockTensorBuffer(out_buf);

        meta.width = out_w;
        meta.height = out_h;
        meta.scene_cut = scene_cut ? 1 : 0;
        meta.inference_ms = infer_ms;
        meta.raw_min = d_min;
        meta.raw_max = d_max;
        meta.confidence = conf;
        return true;
    }
};

struct PendingInput {
    bool valid = false;
    int64_t frame_seq = -1;
    int64_t media_pts_ms = -1;
    int32_t generation = 0;
    int32_t width = 0;
    int32_t height = 0;
    int32_t flip_y = 1;
    std::vector<uint8_t> rgba;
};

struct CompletedOutput {
    bool valid = false;
    AbpDepthResultMeta meta{};
    std::vector<uint16_t> r16;
};

} // namespace

struct AbpDepthEngineImpl {
    // Config (immutable after construction)
    std::string model_path;
    int32_t owned_fd = -1;
    int64_t fd_offset = 0;
    int64_t fd_length = 0;
    std::string runtime_lib_dir;
    std::string cache_dir;
    std::string cache_key;
    bool want_gpu = true;
    bool gpu_priority_low = true;
    int32_t kernel_batch_size = 4;

    // Shared state (held by shared_ptr so abp_depth_destroy never stalls the 90 Hz XR thread
    // if a cold OpenCL compile or active GPU inference is still in progress).
    std::mutex mu;
    std::condition_variable cv;
    std::condition_variable cv_done;
    bool stop_requested = false;
    bool worker_done = false;
    bool busy_in_init = true;
    bool busy_in_infer = false;
    int32_t state = ABP_DEPTH_STATE_INITIALIZING;
    int32_t active_generation = 0;
    bool temporal_reset_pending = true;
    AbpDepthEngineInfo info{};
    std::string backend_name = "Initializing";
    std::string last_error;

    PendingInput pending;
    CompletedOutput completed;

#if defined(__ANDROID__)
    std::mutex wakeup_mu;
    JavaVM* jvm = nullptr;
    jobject wakeup_ref = nullptr;
    jmethodID wakeup_run_mid = nullptr;
    bool wakeup_pending = false;
    bool wakeup_closed = false;

    static void call_wakeup(JNIEnv* env, jobject callback, jmethodID mid) {
        if (callback) env->CallVoidMethod(callback, mid);
        if (env->ExceptionCheck()) env->ExceptionClear();
    }

    void set_wakeup_callback(JNIEnv* env, jobject callback) {
        JavaVM* vm = nullptr;
        jmethodID mid = nullptr;
        if (callback) {
            if (env->GetJavaVM(&vm) != JNI_OK) return;
            jclass runnable = env->FindClass("java/lang/Runnable");
            if (!runnable) return;
            mid = env->GetMethodID(runnable, "run", "()V");
            env->DeleteLocalRef(runnable);
            if (!mid) return;
        }
        bool deliver_pending = false;
        {
            std::lock_guard<std::mutex> lock(wakeup_mu);
            jobject ref = nullptr;
            if (callback && !wakeup_closed) {
                ref = env->NewGlobalRef(callback);
                if (!ref) return;
                jvm = vm;
            }
            if (wakeup_ref) env->DeleteGlobalRef(wakeup_ref);
            wakeup_ref = ref;
            wakeup_run_mid = ref ? mid : nullptr;
            // Initialization can finish (or fail and exit) before Java registers.
            if (callback && wakeup_pending) {
                wakeup_pending = false;
                deliver_pending = true;
            }
        }
        if (deliver_pending) call_wakeup(env, callback, mid);
    }

    // Called with wakeup_mu held. JNIEnv belongs only to the calling thread.
    bool ensure_wakeup_env(JNIEnv*& env, bool& did_attach) {
        if (env) return true;
        const jint status = jvm->GetEnv(reinterpret_cast<void**>(&env), JNI_VERSION_1_6);
        if (status == JNI_OK) return true;
        if (status != JNI_EDETACHED || jvm->AttachCurrentThread(&env, nullptr) != JNI_OK) return false;
        did_attach = true;
        return true;
    }

    void notify_wakeup(JNIEnv*& attached_env, bool& did_attach) {
        jobject local;
        jmethodID mid;
        {
            std::lock_guard<std::mutex> lock(wakeup_mu);
            if (!jvm || !wakeup_ref || !wakeup_run_mid) {
                wakeup_pending = true;
                return;
            }
            if (!ensure_wakeup_env(attached_env, did_attach)) return;
            local = attached_env->NewLocalRef(wakeup_ref);
            mid = wakeup_run_mid;
        }
        call_wakeup(attached_env, local, mid);
        if (local) attached_env->DeleteLocalRef(local);
    }

    void finish_wakeup(JNIEnv* attached_env, bool did_attach) {
        JavaVM* vm;
        {
            std::lock_guard<std::mutex> lock(wakeup_mu);
            wakeup_closed = true;
            vm = jvm;
            if (wakeup_ref && ensure_wakeup_env(attached_env, did_attach)) {
                attached_env->DeleteGlobalRef(wakeup_ref);
                wakeup_ref = nullptr;
                wakeup_run_mid = nullptr;
            }
        }
        if (did_attach && vm) vm->DetachCurrentThread();
    }
#endif

    ~AbpDepthEngineImpl() { close_owned_fd(); }

    void close_owned_fd() {
#if !defined(_WIN32)
        if (owned_fd >= 0) {
            close(owned_fd);
            owned_fd = -1;
        }
#endif
    }

    void mark_done() {
        std::lock_guard<std::mutex> lock(mu);
        if (state != ABP_DEPTH_STATE_ERROR) {
            state = ABP_DEPTH_STATE_SHUTDOWN;
            info.state = ABP_DEPTH_STATE_SHUTDOWN;
        }
        worker_done = true;
        cv_done.notify_all();
    }

    void run_loop() {
#if defined(__ANDROID__)
        // The worker and the XNNPACK threads it creates must yield to the video GL thread.
        setpriority(PRIO_PROCESS, 0, 2);
        log_info("Depth worker tid=%ld nice=%d", syscall(SYS_gettid), getpriority(PRIO_PROCESS, 0));
        JNIEnv* attached_env = nullptr;
        bool did_attach = false;
#endif
        LiteRtSession session;
        std::string err;
        bool ok = false;
        {
            // Serialize LiteRT environment/program-cache compilation across rapid orientation switches.
            std::lock_guard<std::mutex> init_lock(litert_init_mutex());
            bool cancelled_before_init = false;
            {
                std::lock_guard<std::mutex> lock(mu);
                cancelled_before_init = stop_requested;
            }
            if (!cancelled_before_init) {
                ok = session.init(
                    model_path, owned_fd, fd_offset, fd_length,
                    runtime_lib_dir, cache_dir, cache_key,
                    want_gpu, gpu_priority_low, kernel_batch_size, err);
            }
            close_owned_fd();
        }

        bool cancelled_after_init = false;
        {
            std::lock_guard<std::mutex> lock(mu);
            busy_in_init = false;
            if (stop_requested) {
                cancelled_after_init = true;
            } else if (!ok) {
                state = ABP_DEPTH_STATE_ERROR;
                info.state = ABP_DEPTH_STATE_ERROR;
                backend_name = "Error";
                last_error = err;
                log_err("DepthEngine worker init failed: %s", err.c_str());
            } else {
                state = ABP_DEPTH_STATE_READY;
                info.state = ABP_DEPTH_STATE_READY;
                info.input_width = session.in_w;
                info.input_height = session.in_h;
                info.output_width = session.out_w;
                info.output_height = session.out_h;
                info.using_gpu = session.using_gpu ? 1 : 0;
                info.fully_gpu_accelerated = session.fully_gpu ? 1 : 0;
                info.init_ms = session.init_ms;
                backend_name = session.backend_name;
            }
        }
#if defined(__ANDROID__)
        if (!cancelled_after_init) notify_wakeup(attached_env, did_attach);
#endif

        bool has_prev_stats = false;
        float ema_lo = 0.0f;
        float ema_hi = 1.0f;
        float prev_grid[12]{};
        bool has_prev_grid = false;
        int32_t last_gen = -1;
        std::vector<uint16_t> scratch_r16;

        while (ok && !cancelled_after_init) {
            PendingInput job;
            bool need_reset = false;
            {
                std::unique_lock<std::mutex> lock(mu);
                cv.wait(lock, [this]() { return stop_requested || pending.valid; });
                if (stop_requested) break;
                job.valid = pending.valid;
                job.frame_seq = pending.frame_seq;
                job.media_pts_ms = pending.media_pts_ms;
                job.generation = pending.generation;
                job.width = pending.width;
                job.height = pending.height;
                job.flip_y = pending.flip_y;
                job.rgba.swap(pending.rgba);
                pending.valid = false;
                need_reset = temporal_reset_pending;
                temporal_reset_pending = false;
                busy_in_infer = true;
            }

            if (job.width != session.in_w || job.height != session.in_h ||
                job.rgba.size() < static_cast<size_t>(job.width) * static_cast<size_t>(job.height) * 4u) {
                std::lock_guard<std::mutex> lock(mu);
                busy_in_infer = false;
                continue;
            }

            if (need_reset || job.generation != last_gen) {
                has_prev_stats = false;
                has_prev_grid = false;
                session.reset_temporal_anchor();
                last_gen = job.generation;
            }

            AbpDepthResultMeta meta{};
            meta.frame_seq = job.frame_seq;
            meta.media_pts_ms = job.media_pts_ms;
            meta.generation = job.generation;
            std::string run_err;
            bool infer_ok = session.infer_rgba_to_r16(
                job.rgba.data(), job.flip_y,
                has_prev_stats, ema_lo, ema_hi,
                prev_grid, has_prev_grid,
                scratch_r16, meta, run_err);

            {
                std::lock_guard<std::mutex> lock(mu);
                busy_in_infer = false;
                if (!infer_ok) {
                    state = ABP_DEPTH_STATE_ERROR;
                    info.state = ABP_DEPTH_STATE_ERROR;
                    last_error = run_err;
                    log_err("DepthEngine inference error: %s", run_err.c_str());
                } else {
                    if (stop_requested) break;
                    // Discard stale frame if generation bumped mid-inference (e.g., seek or video switch).
                    if (job.generation < active_generation) continue;
                    completed.meta = meta;
                    completed.r16.swap(scratch_r16);
                    completed.valid = true;
                    info.completed_frames++;
                }
            }
#if defined(__ANDROID__)
            notify_wakeup(attached_env, did_attach);
#endif
            if (!infer_ok) break;
        }

        {
            std::lock_guard<std::mutex> init_lock(litert_init_mutex());
            session.destroy();
        }
#if defined(__ANDROID__)
        finish_wakeup(attached_env, did_attach);
#endif
        mark_done();
    }
};

struct AbpDepthEngine {
    std::shared_ptr<AbpDepthEngineImpl> impl;
    std::thread worker;

    explicit AbpDepthEngine(std::shared_ptr<AbpDepthEngineImpl> p) : impl(std::move(p)) {}

    void start() {
        auto self = impl;
        worker = std::thread([self]() { self->run_loop(); });
    }

    void stop_nonblocking() {
        if (!impl) return;
        bool finished_fast = false;
        {
            std::unique_lock<std::mutex> lock(impl->mu);
            impl->stop_requested = true;
            impl->cv.notify_all();
            // Cold OpenCL compile (busy_in_init) can take 2-3s: never stall the 90 Hz XR thread.
            // Mid-inference (busy_in_infer) takes ~30-40ms: wait at most 5ms then detach.
            // Idle shutdown only runs session.destroy() (~10-20ms on Adreno): join cleanly up to 150ms.
            const int wait_ms = impl->busy_in_init ? 0 : (impl->busy_in_infer ? 5 : 150);
            if (wait_ms > 0 && worker.get_id() != std::this_thread::get_id()) {
                finished_fast = impl->cv_done.wait_for(
                    lock, std::chrono::milliseconds(wait_ms), [this]() { return impl->worker_done; });
            } else {
                finished_fast = impl->worker_done;
            }
        }
        if (worker.joinable()) {
            if (finished_fast) {
                worker.join();
#if defined(__ANDROID__)
                impl->finish_wakeup(nullptr, false);
#endif
            } else {
                // Worker is mid-compile or mid-inference; detach so XR main thread never drops a frame.
                // The worker owns a shared_ptr<AbpDepthEngineImpl> and frees all LiteRT resources on exit.
                worker.detach();
            }
        }
    }
};

extern "C" {

ABP_API AbpDepthEngine* abp_depth_create_async(
    const char* model_path,
    const char* runtime_lib_dir,
    const char* cache_dir,
    const char* cache_key,
    int32_t use_gpu,
    int32_t gpu_priority_low,
    int32_t kernel_batch_size) {
    if (!model_path || !model_path[0]) return nullptr;
    auto impl = std::make_shared<AbpDepthEngineImpl>();
    impl->model_path = model_path;
    impl->owned_fd = -1;
    if (runtime_lib_dir) impl->runtime_lib_dir = runtime_lib_dir;
    if (cache_dir) impl->cache_dir = cache_dir;
    if (cache_key) impl->cache_key = cache_key;
    impl->want_gpu = use_gpu != 0;
    impl->gpu_priority_low = gpu_priority_low != 0;
    impl->kernel_batch_size = kernel_batch_size;
    auto* eng = new AbpDepthEngine(std::move(impl));
    eng->start();
    return eng;
}

ABP_API AbpDepthEngine* abp_depth_create_from_fd_async(
    int32_t fd,
    int64_t offset,
    int64_t length,
    const char* runtime_lib_dir,
    const char* cache_dir,
    const char* cache_key,
    int32_t use_gpu,
    int32_t gpu_priority_low,
    int32_t kernel_batch_size) {
#if defined(_WIN32)
    (void)fd; (void)offset; (void)length; (void)runtime_lib_dir;
    (void)cache_dir; (void)cache_key; (void)use_gpu; (void)gpu_priority_low; (void)kernel_batch_size;
    return nullptr;
#else
    if (fd < 0 || offset < 0 || length <= 0) return nullptr;
    int dup_fd = dup(fd);
    if (dup_fd < 0) return nullptr;
    auto impl = std::make_shared<AbpDepthEngineImpl>();
    impl->owned_fd = dup_fd;
    impl->fd_offset = offset;
    impl->fd_length = length;
    if (runtime_lib_dir) impl->runtime_lib_dir = runtime_lib_dir;
    if (cache_dir) impl->cache_dir = cache_dir;
    if (cache_key) impl->cache_key = cache_key;
    impl->want_gpu = use_gpu != 0;
    impl->gpu_priority_low = gpu_priority_low != 0;
    impl->kernel_batch_size = kernel_batch_size;
    auto* eng = new AbpDepthEngine(std::move(impl));
    eng->start();
    return eng;
#endif
}

ABP_API void abp_depth_destroy(AbpDepthEngine* engine) {
    if (!engine) return;
    engine->stop_nonblocking();
    delete engine;
}

ABP_API int32_t abp_depth_get_info(
    AbpDepthEngine* engine,
    AbpDepthEngineInfo* out_info,
    char* backend_buf,
    int32_t backend_cap,
    char* err_buf,
    int32_t err_cap) {
    if (!engine || !engine->impl) return ABP_DEPTH_STATE_ERROR;
    auto& impl = *engine->impl;
    std::lock_guard<std::mutex> lock(impl.mu);
    if (out_info) *out_info = impl.info;
    copy_cstr(backend_buf, backend_cap, impl.backend_name);
    copy_cstr(err_buf, err_cap, impl.last_error);
    return impl.state;
}

ABP_API int32_t abp_depth_submit_rgba(
    AbpDepthEngine* engine,
    const uint8_t* rgba,
    int32_t width,
    int32_t height,
    int64_t frame_seq,
    int64_t media_pts_ms,
    int32_t generation,
    int32_t flip_y) {
    if (!engine || !engine->impl || !rgba || width <= 0 || height <= 0) return 0;
    auto& impl = *engine->impl;
    const size_t bytes = static_cast<size_t>(width) * static_cast<size_t>(height) * 4u;
    {
        std::lock_guard<std::mutex> lock(impl.mu);
        if (impl.state != ABP_DEPTH_STATE_READY || impl.stop_requested) return 0;
        if (width != impl.info.input_width || height != impl.info.input_height) return 0;
        if (generation > impl.active_generation) {
            impl.active_generation = generation;
            impl.temporal_reset_pending = true;
            impl.completed.valid = false;
        } else if (generation < impl.active_generation) {
            return 0;
        }
        impl.pending.rgba.resize(bytes);
        std::memcpy(impl.pending.rgba.data(), rgba, bytes);
        impl.pending.frame_seq = frame_seq;
        impl.pending.media_pts_ms = media_pts_ms;
        impl.pending.generation = generation;
        impl.pending.width = width;
        impl.pending.height = height;
        impl.pending.flip_y = flip_y;
        impl.pending.valid = true;
    }
    impl.cv.notify_one();
    return 1;
}

ABP_API void abp_depth_reset_temporal(AbpDepthEngine* engine, int32_t new_generation) {
    if (!engine || !engine->impl) return;
    auto& impl = *engine->impl;
    std::lock_guard<std::mutex> lock(impl.mu);
    if (new_generation > impl.active_generation) {
        impl.active_generation = new_generation;
    }
    impl.temporal_reset_pending = true;
    impl.pending.valid = false;
    impl.completed.valid = false;
}

ABP_API int32_t abp_depth_try_acquire_r16(
    AbpDepthEngine* engine,
    uint16_t* out_r16,
    int32_t out_cap_elements,
    AbpDepthResultMeta* out_meta) {
    if (!engine || !engine->impl || !out_r16 || !out_meta) return 0;
    auto& impl = *engine->impl;
    std::lock_guard<std::mutex> lock(impl.mu);
    if (!impl.completed.valid) return 0;
    const size_t need = impl.completed.r16.size();
    if (out_cap_elements < 0 || static_cast<size_t>(out_cap_elements) < need) return -1;
    std::memcpy(out_r16, impl.completed.r16.data(), need * sizeof(uint16_t));
    *out_meta = impl.completed.meta;
    impl.completed.valid = false;
    return 1;
}

ABP_API int32_t abp_depth_try_acquire_fp16(
    AbpDepthEngine* engine,
    uint16_t* out_fp16,
    int32_t out_cap_elements,
    AbpDepthResultMeta* out_meta) {
    if (!engine || !engine->impl || !out_fp16 || !out_meta) return 0;
    auto& impl = *engine->impl;
    std::lock_guard<std::mutex> lock(impl.mu);
    if (!impl.completed.valid) return 0;
    const size_t need = impl.completed.r16.size();
    if (out_cap_elements < 0 || static_cast<size_t>(out_cap_elements) < need) return -1;
    const uint16_t* src = impl.completed.r16.data();
    constexpr float kInv65535 = 1.0f / 65535.0f;
    for (size_t i = 0; i < need; ++i) {
        out_fp16[i] = unit_float_to_fp16(static_cast<float>(src[i]) * kInv65535);
    }
    *out_meta = impl.completed.meta;
    impl.completed.valid = false;
    return 1;
}

ABP_API int32_t abp_depth_run_selftest(
    const char* model_path,
    int32_t fd,
    int64_t offset,
    int64_t length,
    const char* runtime_lib_dir,
    const char* cache_dir,
    const char* cache_key,
    int32_t use_gpu,
    char* summary_buf,
    int32_t summary_cap) {
    LiteRtSession sess;
    std::string err;
    int use_fd = -1;
#if !defined(_WIN32)
    if (fd >= 0 && offset >= 0 && length > 0) use_fd = dup(fd);
#else
    (void)fd; (void)offset; (void)length;
#endif
    bool init_ok = false;
    {
        std::lock_guard<std::mutex> init_lock(litert_init_mutex());
        init_ok = sess.init(
            model_path ? model_path : "",
            use_fd, offset, length,
            runtime_lib_dir ? runtime_lib_dir : "",
            cache_dir ? cache_dir : "",
            cache_key ? cache_key : "",
            use_gpu != 0, true, use_gpu != 0 ? 4 : 3, err);
    }
#if !defined(_WIN32)
    if (use_fd >= 0) close(use_fd);
#endif
    if (!init_ok) {
        copy_cstr(summary_buf, summary_cap, "init_failed:" + err);
        return 0;
    }

    const int32_t W = sess.in_w;
    const int32_t H = sess.in_h;
    std::vector<uint8_t> rgba(static_cast<size_t>(W) * static_cast<size_t>(H) * 4u, 255);
    // Synthetic upright scene: sky (top), ground (bottom), near person-like foreground pillar (center-bottom)
    for (int32_t y = 0; y < H; ++y) {
        for (int32_t x = 0; x < W; ++x) {
            const bool fg = (y >= H * 35 / 100 && y < H * 96 / 100 && x >= W * 36 / 100 && x < W * 64 / 100);
            uint8_t r = fg ? 218 : (y < H / 2 ? 115 : 90);
            uint8_t g = fg ? 140 : (y < H / 2 ? 178 : 115);
            uint8_t b = fg ? 115 : (y < H / 2 ? 250 : 64);
            size_t idx = (static_cast<size_t>(y) * static_cast<size_t>(W) + static_cast<size_t>(x)) * 4u;
            rgba[idx + 0] = r;
            rgba[idx + 1] = g;
            rgba[idx + 2] = b;
            rgba[idx + 3] = 255;
        }
    }

    bool has_prev_stats = false, has_prev_grid = false;
    float ema_lo = 0, ema_hi = 1, prev_grid[12]{};
    std::vector<uint16_t> r16;
    AbpDepthResultMeta meta{};
    if (!sess.infer_rgba_to_r16(
            rgba.data(), /*flip_y=*/0,
            has_prev_stats, ema_lo, ema_hi,
            prev_grid, has_prev_grid,
            r16, meta, err)) {
        copy_cstr(summary_buf, summary_cap, "infer_failed:" + err);
        return 0;
    }

    double sky_sum = 0.0, fg_sum = 0.0;
    int sky_n = 0, fg_n = 0;
    float min_v = 1.0f, max_v = 0.0f;
    for (int32_t y = 0; y < meta.height; ++y) {
        for (int32_t x = 0; x < meta.width; ++x) {
            float v = r16[static_cast<size_t>(y) * static_cast<size_t>(meta.width) + static_cast<size_t>(x)] / 65535.0f;
            if (v < min_v) min_v = v;
            if (v > max_v) max_v = v;
            if (y < meta.height * 25 / 100 && x < meta.width * 30 / 100) { sky_sum += v; sky_n++; }
            if (y >= meta.height * 55 / 100 && y < meta.height * 90 / 100 &&
                x >= meta.width * 42 / 100 && x < meta.width * 58 / 100) { fg_sum += v; fg_n++; }
        }
    }
    const float sky_mean = sky_n > 0 ? static_cast<float>(sky_sum / sky_n) : 0.0f;
    const float fg_mean = fg_n > 0 ? static_cast<float>(fg_sum / fg_n) : 0.0f;
    const bool ok = (max_v - min_v) > 0.25f && fg_mean > sky_mean + 0.15f && meta.confidence > 0.3f;

    char buf[256];
    std::snprintf(buf, sizeof(buf),
        "ok=%d backend=%s in=%dx%d ms=%.1f init_ms=%.1f range=[%.3f,%.3f] fg=%.3f sky=%.3f conf=%.2f",
        ok ? 1 : 0, sess.backend_name.c_str(), W, H, meta.inference_ms, sess.init_ms,
        min_v, max_v, fg_mean, sky_mean, meta.confidence);
    copy_cstr(summary_buf, summary_cap, buf);
    return ok ? 1 : 0;
}

} // extern "C"

#if defined(__ANDROID__)
namespace {

std::string jstring_to_utf8(JNIEnv* env, jstring s) {
    if (!env || !s) return {};
    const char* chars = env->GetStringUTFChars(s, nullptr);
    if (!chars) return {};
    std::string out(chars);
    env->ReleaseStringUTFChars(s, chars);
    return out;
}

} // namespace

extern "C" {

JNIEXPORT jlong JNICALL
Java_com_abplayer_xr_NativeDepthPipeline_nativeCreateFromFdAsync(
    JNIEnv* env,
    jclass,
    jint fd,
    jlong offset,
    jlong length,
    jstring runtime_lib_dir,
    jstring cache_dir,
    jstring cache_key,
    jint use_gpu,
    jint gpu_priority_low,
    jint kernel_batch_size) {
    std::string lib_dir = jstring_to_utf8(env, runtime_lib_dir);
    std::string c_dir = jstring_to_utf8(env, cache_dir);
    std::string c_key = jstring_to_utf8(env, cache_key);
    AbpDepthEngine* eng = abp_depth_create_from_fd_async(
        static_cast<int32_t>(fd),
        static_cast<int64_t>(offset),
        static_cast<int64_t>(length),
        lib_dir.c_str(),
        c_dir.c_str(),
        c_key.c_str(),
        static_cast<int32_t>(use_gpu),
        static_cast<int32_t>(gpu_priority_low),
        static_cast<int32_t>(kernel_batch_size));
    return reinterpret_cast<jlong>(eng);
}

JNIEXPORT jlong JNICALL
Java_com_abplayer_xr_NativeDepthPipeline_nativeCreateAsync(
    JNIEnv* env,
    jclass,
    jstring model_path,
    jstring runtime_lib_dir,
    jstring cache_dir,
    jstring cache_key,
    jint use_gpu,
    jint gpu_priority_low,
    jint kernel_batch_size) {
    std::string m_path = jstring_to_utf8(env, model_path);
    std::string lib_dir = jstring_to_utf8(env, runtime_lib_dir);
    std::string c_dir = jstring_to_utf8(env, cache_dir);
    std::string c_key = jstring_to_utf8(env, cache_key);
    AbpDepthEngine* eng = abp_depth_create_async(
        m_path.c_str(),
        lib_dir.c_str(),
        c_dir.c_str(),
        c_key.c_str(),
        static_cast<int32_t>(use_gpu),
        static_cast<int32_t>(gpu_priority_low),
        static_cast<int32_t>(kernel_batch_size));
    return reinterpret_cast<jlong>(eng);
}

JNIEXPORT void JNICALL
Java_com_abplayer_xr_NativeDepthPipeline_nativeSetWakeupCallback(
    JNIEnv* env, jclass, jlong handle, jobject callback) {
    if (handle == 0) return;
    reinterpret_cast<AbpDepthEngine*>(handle)->impl->set_wakeup_callback(env, callback);
}

JNIEXPORT void JNICALL
Java_com_abplayer_xr_NativeDepthPipeline_nativeDestroy(
    JNIEnv*,
    jclass,
    jlong handle) {
    if (handle == 0) return;
    abp_depth_destroy(reinterpret_cast<AbpDepthEngine*>(handle));
}

JNIEXPORT jint JNICALL
Java_com_abplayer_xr_NativeDepthPipeline_nativeGetInfo(
    JNIEnv* env,
    jclass,
    jlong handle,
    jintArray out_ints,
    jfloatArray out_floats,
    jobjectArray out_strings) {
    if (handle == 0) return ABP_DEPTH_STATE_SHUTDOWN;
    AbpDepthEngineInfo info{};
    char backend[64]{};
    char err[256]{};
    int32_t st = abp_depth_get_info(
        reinterpret_cast<AbpDepthEngine*>(handle),
        &info,
        backend, static_cast<int32_t>(sizeof(backend)),
        err, static_cast<int32_t>(sizeof(err)));
    if (out_ints && env->GetArrayLength(out_ints) >= 8) {
        jint vals[8] = {
            info.state,
            info.input_width,
            info.input_height,
            info.output_width,
            info.output_height,
            info.using_gpu,
            info.fully_gpu_accelerated,
            info.completed_frames
        };
        env->SetIntArrayRegion(out_ints, 0, 8, vals);
    }
    if (out_floats && env->GetArrayLength(out_floats) >= 1) {
        jfloat fvals[1] = { info.init_ms };
        env->SetFloatArrayRegion(out_floats, 0, 1, fvals);
    }
    if (out_strings && env->GetArrayLength(out_strings) >= 2) {
        jstring j_backend = env->NewStringUTF(backend);
        jstring j_err = env->NewStringUTF(err);
        if (j_backend) {
            env->SetObjectArrayElement(out_strings, 0, j_backend);
            env->DeleteLocalRef(j_backend);
        }
        if (j_err) {
            env->SetObjectArrayElement(out_strings, 1, j_err);
            env->DeleteLocalRef(j_err);
        }
    }
    return static_cast<jint>(st);
}

JNIEXPORT jint JNICALL
Java_com_abplayer_xr_NativeDepthPipeline_nativeSubmitRgba(
    JNIEnv* env,
    jclass,
    jlong handle,
    jobject rgba_direct_buf,
    jint width,
    jint height,
    jlong frame_seq,
    jlong media_pts_ms,
    jint generation,
    jint flip_y) {
    if (handle == 0 || !rgba_direct_buf || width <= 0 || height <= 0) return 0;
    void* ptr = env->GetDirectBufferAddress(rgba_direct_buf);
    jlong cap = env->GetDirectBufferCapacity(rgba_direct_buf);
    const jlong need = static_cast<jlong>(width) * static_cast<jlong>(height) * 4LL;
    if (!ptr || cap < need) return 0;
    return static_cast<jint>(abp_depth_submit_rgba(
        reinterpret_cast<AbpDepthEngine*>(handle),
        static_cast<const uint8_t*>(ptr),
        static_cast<int32_t>(width),
        static_cast<int32_t>(height),
        static_cast<int64_t>(frame_seq),
        static_cast<int64_t>(media_pts_ms),
        static_cast<int32_t>(generation),
        static_cast<int32_t>(flip_y)));
}

JNIEXPORT void JNICALL
Java_com_abplayer_xr_NativeDepthPipeline_nativeResetTemporal(
    JNIEnv*,
    jclass,
    jlong handle,
    jint new_generation) {
    if (handle == 0) return;
    abp_depth_reset_temporal(
        reinterpret_cast<AbpDepthEngine*>(handle),
        static_cast<int32_t>(new_generation));
}

JNIEXPORT jint JNICALL
Java_com_abplayer_xr_NativeDepthPipeline_nativeTryAcquireDepth(
    JNIEnv* env,
    jclass,
    jlong handle,
    jobject out_direct_buf,
    jint format_mode,
    jlongArray out_longs,
    jintArray out_ints,
    jfloatArray out_floats) {
    if (handle == 0 || !out_direct_buf) return 0;
    void* ptr = env->GetDirectBufferAddress(out_direct_buf);
    jlong cap = env->GetDirectBufferCapacity(out_direct_buf);
    if (!ptr || cap <= 0) return 0;

    auto* engine = reinterpret_cast<AbpDepthEngine*>(handle);
    if (!engine->impl) return 0;
    auto& impl = *engine->impl;
    AbpDepthResultMeta meta{};
    {
        std::lock_guard<std::mutex> lock(impl.mu);
        if (!impl.completed.valid) return 0;
        const size_t need = impl.completed.r16.size();
        const size_t elem_bytes = (format_mode == 1) ? sizeof(uint16_t) : sizeof(uint8_t);
        if (static_cast<size_t>(cap) < need * elem_bytes) return -1;
        const uint16_t* src = impl.completed.r16.data();
        if (format_mode == 1) {
            auto* dst = static_cast<uint16_t*>(ptr);
            constexpr float kInv65535 = 1.0f / 65535.0f;
            for (size_t i = 0; i < need; ++i) {
                dst[i] = unit_float_to_fp16(static_cast<float>(src[i]) * kInv65535);
            }
        } else {
            auto* dst = static_cast<uint8_t*>(ptr);
            for (size_t i = 0; i < need; ++i) {
                dst[i] = static_cast<uint8_t>(src[i] >> 8);
            }
        }
        meta = impl.completed.meta;
        impl.completed.valid = false;
    }

    if (out_longs && env->GetArrayLength(out_longs) >= 2) {
        jlong lvals[2] = { meta.frame_seq, meta.media_pts_ms };
        env->SetLongArrayRegion(out_longs, 0, 2, lvals);
    }
    if (out_ints && env->GetArrayLength(out_ints) >= 4) {
        jint ivals[4] = { meta.generation, meta.width, meta.height, meta.scene_cut };
        env->SetIntArrayRegion(out_ints, 0, 4, ivals);
    }
    if (out_floats && env->GetArrayLength(out_floats) >= 4) {
        jfloat fvals[4] = { meta.inference_ms, meta.raw_min, meta.raw_max, meta.confidence };
        env->SetFloatArrayRegion(out_floats, 0, 4, fvals);
    }
    return 1;
}

} // extern "C"
#endif
