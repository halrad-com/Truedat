/*
 * truedat x9: TempoCNN's network, run without TensorFlow (output-x64.9).
 *
 * The extractor's own tempo (rhythm.bpm, Degara beat tracker) folds every tempo
 * into about one octave around 120 BPM: fast music reads at half its tempo and
 * slow music at double. TempoCNN (Schreiber and Muller, ISMIR 2018; the models
 * Essentia publishes) does not, and it is small enough to run in plain C++.
 *
 * The network, in Essentia's own order (TensorflowPredictTempoCNN feeds it
 * patches of 256 mel-band frames, standardized, laid out mel by frame):
 *   12 convolutions, each 'same'-padded, with bias, then ReLU, then batch norm
 *   a 2x2 max pool after convolutions 2, 4, 6, 8 and 10, and a 1x2 pool (time
 *     only) after 12 - so 40x256 becomes 1x4
 *   a 1x1 convolution to 256 classes, ReLU, the mean over the 4 remaining
 *     positions, and softmax
 * Class i means i + 30 BPM.
 *
 * The weights are the float32 of Essentia's frozen graphs in layer order - per
 * convolution the kernel (OIHW), bias, then the batch norm scale, bias, mean
 * and variance; the 1x1 layer last as kernel and bias - compiled in as bit
 * patterns by essentia-build/tempocnn/gen_weights.py, so the exe stays single
 * file and needs no model on disk.
 *
 * This is a value-for-value port of the managed reference at
 * truedat/docs/reviews/2026-12-08-tempocnn-reference/TempoCnn.cs, which was
 * itself checked against Essentia's TensorFlow run of the same audio. The
 * arithmetic is kept in the same order and the same types as that reference
 * (float through the convolutions, double for the output layer's mean and the
 * softmax) on purpose: a different summation order is a different number.
 *
 * Free of Essentia and FFmpeg types, header-only, so a native ASan test can
 * drive it - the same shape as audioloader_spool.h.
 */

#ifndef ESSENTIA_TEMPOCNN_NET_H
#define ESSENTIA_TEMPOCNN_NET_H

#include <cmath>
#include <cstddef>
#include <cstring>
#include <string>
#include <utility>
#include <vector>

namespace essentia {
namespace tempocnn {

const int kBands = 40;          // mel bands: the input's height
const int kFrameSize = 1024;    // samples per analysis frame
const int kHopSize = 512;
const int kPatchFrames = 256;   // frames the network sees at once (about 11.9 s)
const int kPatchHop = 128;
const int kClasses = 256;
const int kBpmOffset = 30;      // class i means i + 30 BPM
const double kSampleRate = 11025.0;
const float kBnEpsilon = 9.99999997e-07f;   // the frozen graphs' batch norm epsilon

// One convolution: output and input channels, kernel height (mel) and width
// (time), and the max pool that follows it (0 = none).
struct LayerShape {
  int out, in, kh, kw, poolH, poolW;
};

// deeptemp-k16-3: kernels one mel band high, so the filters run along time only.
inline const LayerShape* deeptempShape() {
  static const LayerShape s[12] = {
    { 16,   1, 1, 5, 0, 0 }, {  16,  16, 1, 3, 2, 2 },
    { 32,  16, 1, 5, 0, 0 }, {  32,  32, 1, 3, 2, 2 },
    { 64,  32, 1, 5, 0, 0 }, {  64,  64, 1, 3, 2, 2 },
    { 64,  64, 1, 5, 0, 0 }, {  64,  64, 1, 3, 2, 2 },
    { 128, 64, 1, 5, 0, 0 }, { 128, 128, 1, 3, 2, 2 },
    { 128, 128, 1, 5, 0, 0 }, { 128, 128, 1, 3, 1, 2 },
  };
  return s;
}

// deepsquare-k16-3: the same channels and pools, square kernels - about four
// times the arithmetic.
inline const LayerShape* deepsquareShape() {
  static const LayerShape s[12] = {
    { 16,   1, 5, 5, 0, 0 }, {  16,  16, 3, 3, 2, 2 },
    { 32,  16, 5, 5, 0, 0 }, {  32,  32, 3, 3, 2, 2 },
    { 64,  32, 5, 5, 0, 0 }, {  64,  64, 3, 3, 2, 2 },
    { 64,  64, 5, 5, 0, 0 }, {  64,  64, 3, 3, 2, 2 },
    { 128, 64, 5, 5, 0, 0 }, { 128, 128, 3, 3, 2, 2 },
    { 128, 128, 5, 5, 0, 0 }, { 128, 128, 3, 3, 1, 2 },
  };
  return s;
}

const int kConvLayers = 12;
const int kOutChannels = 128;   // the last convolution's channels, the 1x1 layer's input

// ---- the models this build carries ----
//
// tempocnn_models.cpp includes one generated weights file (from
// essentia-build/tempocnn/gen_weights.py) per model its flags ask for, and
// registerBuiltinModels() adds them here. Asking for a model this build does
// not carry then says so by name instead of failing to link.
struct Weights {
  const LayerShape* shape;
  const unsigned int* words;
  unsigned int count;
};

inline std::vector<std::pair<std::string, Weights> >& models() {
  static std::vector<std::pair<std::string, Weights> > m;
  return m;
}

// Defined in tempocnn_models.cpp. It is CALLED rather than left to a start-up
// object on purpose: the extractor links libessentia.a, and a static library's
// object file is pulled in only when something references a symbol in it, so a
// file whose whole contribution was a static initializer would be dropped and
// the build would carry no models at all - which is exactly what happened the
// first time this was built.
void registerBuiltinModels();

inline void ensureModels() {
  static bool done = false;
  if (!done) { done = true; registerBuiltinModels(); }
}

inline const Weights* findModel(const std::string& name) {
  ensureModels();
  std::vector<std::pair<std::string, Weights> >& m = models();
  for (size_t i = 0; i < m.size(); i++) if (m[i].first == name) return &m[i].second;
  return 0;
}

inline std::string modelNames() {
  ensureModels();
  std::vector<std::pair<std::string, Weights> >& m = models();
  std::string s;
  for (size_t i = 0; i < m.size(); i++) { if (i) s += ", "; s += m[i].first; }
  return s.empty() ? "(none)" : s;
}

// Called by registerBuiltinModels(), once per generated weights file.
inline bool addModel(const char* name, const LayerShape* shape,
                     const unsigned int* words, unsigned int count) {
  Weights w;
  w.shape = shape;
  w.words = words;
  w.count = count;
  models().push_back(std::make_pair(std::string(name), w));
  return true;
}

// How many float32 a model's weight file must hold, from its layer table.
inline unsigned int weightCount(const LayerShape* shape) {
  unsigned int n = 0;
  for (int l = 0; l < kConvLayers; l++) {
    n += (unsigned int)(shape[l].out * shape[l].in * shape[l].kh * shape[l].kw);
    n += (unsigned int)(5 * shape[l].out);   // bias + batch norm scale, bias, mean, variance
  }
  n += (unsigned int)(kClasses * kOutChannels + kClasses);   // the 1x1 output layer
  return n;
}

// The network with its weights resolved and its scratch allocated.
class Net {
 public:
  Net() : _shape(0), _ok(false) {}

  // Loads the named model, if this build carries it.
  bool load(const std::string& name) {
    const Weights* w = findModel(name);
    if (!w) {
      _ok = false;
      _why = "TempoCNN: this build carries no model named '" + name + "'; it has: " + modelNames();
      return false;
    }
    return load(w->shape, w->words, w->count);
  }

  // Takes the model's layer table and its weights as the bit patterns the
  // generated source holds. False (with why() set) if the weights do not fit
  // the table - which would mean the two came from different models.
  bool load(const LayerShape* shape, const unsigned int* words, unsigned int count) {
    _shape = shape;
    _layers.clear();
    _ok = false;
    _why.clear();
    const unsigned int want = weightCount(shape);
    if (count != want) {
      _why = "TempoCNN weights: " + toStr(count) + " values, want " + toStr(want);
      return false;
    }
    unsigned int at = 0;
    _layers.resize(kConvLayers);
    for (int l = 0; l < kConvLayers; l++) {
      Layer& L = _layers[l];
      L.s = shape[l];
      const int o = L.s.out;
      L.kernel.resize((size_t)(o * L.s.in * L.s.kh * L.s.kw));
      for (size_t i = 0; i < L.kernel.size(); i++) L.kernel[i] = asFloat(words[at++]);
      L.bias.resize((size_t)o);
      for (int c = 0; c < o; c++) L.bias[c] = asFloat(words[at++]);
      // batch norm folded into one multiply and one add per channel, as the
      // managed reference does: scale / sqrt(variance + eps), bias - mean * that
      std::vector<float> scale((size_t)o), bnBias((size_t)o), mean((size_t)o), variance((size_t)o);
      for (int c = 0; c < o; c++) scale[c] = asFloat(words[at++]);
      for (int c = 0; c < o; c++) bnBias[c] = asFloat(words[at++]);
      for (int c = 0; c < o; c++) mean[c] = asFloat(words[at++]);
      for (int c = 0; c < o; c++) variance[c] = asFloat(words[at++]);
      L.bnMul.resize((size_t)o);
      L.bnAdd.resize((size_t)o);
      for (int c = 0; c < o; c++) {
        const float m = scale[c] / (float)std::sqrt((double)variance[c] + (double)kBnEpsilon);
        L.bnMul[c] = m;
        L.bnAdd[c] = bnBias[c] - mean[c] * m;
      }
    }
    _outKernel.resize((size_t)(kClasses * kOutChannels));
    for (size_t i = 0; i < _outKernel.size(); i++) _outKernel[i] = asFloat(words[at++]);
    _outBias.resize((size_t)kClasses);
    for (int c = 0; c < kClasses; c++) _outBias[c] = asFloat(words[at++]);
    if (at != count) {   // cannot happen given the count check; kept as a hard stop
      _why = "TempoCNN weights: read " + toStr(at) + " of " + toStr(count);
      return false;
    }
    allocate();
    _ok = true;
    return true;
  }

  bool ok() const { return _ok; }
  const std::string& why() const { return _why; }

  // One patch (kBands * kPatchFrames values, mel by frame, already standardized)
  // to its 256 class probabilities.
  void predict(const float* input, float* probs) {
    int c = 1, h = kBands, w = kPatchFrames;
    const float* x = input;
    for (int l = 0; l < kConvLayers; l++) {
      const Layer& L = _layers[l];
      conv(x, c, h, w, L, &_b[0]);   // never in place: the result goes to the spare buffer
      _a.swap(_b);
      c = L.s.out;
      if (L.s.poolH > 0) {
        maxPool(&_a[0], c, h, w, L.s.poolH, L.s.poolW, &_b[0]);
        _a.swap(_b);
        h /= L.s.poolH;
        w /= L.s.poolW;
      }
      x = &_a[0];
    }
    // the 1x1 convolution to 256 classes, ReLU, the mean over the remaining
    // positions, then softmax
    const int hw = h * w;
    double logits[kClasses];
    for (int o = 0; o < kClasses; o++) {
      double acc = 0.0;
      for (int pos = 0; pos < hw; pos++) {
        float v = _outBias[(size_t)o];
        for (int i = 0; i < c; i++) v += _outKernel[(size_t)(o * c + i)] * x[i * hw + pos];
        acc += v > 0.0f ? (double)v : 0.0;
      }
      logits[o] = acc / hw;
    }
    double top = logits[0];
    for (int o = 1; o < kClasses; o++) if (logits[o] > top) top = logits[o];
    double z = 0.0;
    for (int o = 0; o < kClasses; o++) z += std::exp(logits[o] - top);
    for (int o = 0; o < kClasses; o++) probs[o] = (float)(std::exp(logits[o] - top) / z);
  }

 private:
  struct Layer {
    LayerShape s;
    std::vector<float> kernel, bias, bnMul, bnAdd;
  };

  // the generated table holds each weight's exact 32-bit pattern
  static float asFloat(unsigned int bits) {
    float f;
    std::memcpy(&f, &bits, sizeof f);
    return f;
  }

  static std::string toStr(unsigned int n) {
    if (n == 0) return "0";
    char buf[16];
    int i = 16;
    while (n) { buf[--i] = (char)('0' + n % 10); n /= 10; }
    return std::string(buf + i, (size_t)(16 - i));
  }

  // Scratch for the two activation buffers and the zero-padded input copy,
  // sized once for the largest any layer needs.
  void allocate() {
    size_t act = 0, pad = 0;
    int h = kBands, w = kPatchFrames, c = 1;
    for (int l = 0; l < kConvLayers; l++) {
      const LayerShape& s = _shape[l];
      const size_t p = (size_t)c * (size_t)(h + 2 * (s.kh / 2)) * (size_t)(w + 2 * (s.kw / 2));
      if (p > pad) pad = p;
      const size_t a = (size_t)s.out * (size_t)h * (size_t)w;
      if (a > act) act = a;
      c = s.out;
      if (s.poolH > 0) { h /= s.poolH; w /= s.poolW; }
    }
    _a.assign(act, 0.0f);
    _b.assign(act, 0.0f);
    _pad.assign(pad, 0.0f);
    _acc.assign((size_t)kPatchFrames, 0.0f);
  }

  // Same-size convolution (zero padding half the kernel each way), bias, ReLU,
  // then the layer's batch norm. Tensors are channel-major: x[ch*h*w + r*w + col].
  void conv(const float* x, int cin, int h, int w, const Layer& L, float* y) {
    const int kh = L.s.kh, k = L.s.kw, padH = kh / 2, padW = k / 2;
    const int plane = h * w, pw = w + 2 * padW, ph = h + 2 * padH, pplane = ph * pw;
    float* xp = &_pad[0];
    // a zero-padded copy of each input plane, so the kernel loops need no edge tests
    const size_t used = (size_t)cin * (size_t)pplane;
    for (size_t i = 0; i < used; i++) xp[i] = 0.0f;
    for (int i = 0; i < cin; i++)
      for (int r = 0; r < h; r++)
        for (int col = 0; col < w; col++)
          xp[i * pplane + (r + padH) * pw + padW + col] = x[i * plane + r * w + col];

    float* acc = &_acc[0];
    const float* K = &L.kernel[0];
    for (int o = 0; o < L.s.out; o++) {
      const int ob = o * plane;
      for (int r = 0; r < h; r++) {
        const float b = L.bias[(size_t)o];
        for (int col = 0; col < w; col++) acc[col] = b;
        for (int i = 0; i < cin; i++) {
          const int kb = (o * cin + i) * kh * k, ib = i * pplane;
          for (int ky = 0; ky < kh; ky++) {
            const int row = ib + (r + ky) * pw, kr = kb + ky * k;
            if (k == 3) {
              const float w0 = K[kr], w1 = K[kr + 1], w2 = K[kr + 2];
              for (int col = 0; col < w; col++) {
                const float* s = xp + row + col;
                acc[col] += w0 * s[0] + w1 * s[1] + w2 * s[2];
              }
            }
            else if (k == 5) {
              const float w0 = K[kr], w1 = K[kr + 1], w2 = K[kr + 2], w3 = K[kr + 3], w4 = K[kr + 4];
              for (int col = 0; col < w; col++) {
                const float* s = xp + row + col;
                acc[col] += w0 * s[0] + w1 * s[1] + w2 * s[2] + w3 * s[3] + w4 * s[4];
              }
            }
            else {
              for (int kx = 0; kx < k; kx++) {
                const float wt = K[kr + kx];
                for (int col = 0; col < w; col++) acc[col] += wt * xp[row + col + kx];
              }
            }
          }
        }
        const float m = L.bnMul[(size_t)o], a = L.bnAdd[(size_t)o];
        float* yo = y + ob + r * w;
        for (int col = 0; col < w; col++) {
          const float v = acc[col];
          yo[col] = (v > 0.0f ? v : 0.0f) * m + a;
        }
      }
    }
  }

  static void maxPool(const float* x, int c, int h, int w, int ph, int pw, float* y) {
    const int oh = h / ph, ow = w / pw;
    for (int ch = 0; ch < c; ch++)
      for (int r = 0; r < oh; r++)
        for (int col = 0; col < ow; col++) {
          const float* base = x + ch * h * w + (r * ph) * w + col * pw;
          float m = base[0];
          for (int a = 0; a < ph; a++)
            for (int b = 0; b < pw; b++) {
              const float v = base[a * w + b];
              if (v > m) m = v;
            }
          y[ch * oh * ow + r * ow + col] = m;
        }
  }

  const LayerShape* _shape;
  bool _ok;
  std::string _why;
  std::vector<Layer> _layers;
  std::vector<float> _outKernel, _outBias;
  std::vector<float> _a, _b, _pad, _acc;
};

// ---- patches ----

// Frames of 11025 Hz audio, Essentia's FrameCutter with its defaults (the first
// frame centered on sample 0, the last the first whose center reaches the end).
inline int frameCount(long long samples) {
  return samples <= 0 ? 0 : (int)((samples + kHopSize - 1) / kHopSize + 1);
}

// Patch p is frames [kPatchHop*p, +kPatchFrames); a last partial patch is
// discarded, as VectorRealToTensor's "discard" does.
inline int patchCount(int frames) {
  return frames < kPatchFrames ? 0 : (frames - kPatchFrames) / kPatchHop + 1;
}

// One patch's network input: mel by frame, standardized over its own 10,240
// values (population standard deviation; a constant patch is left at zero, as
// TensorNormalize's skipConstantSlices does). `frames` holds kPatchFrames
// consecutive frames of kBands values each, oldest first.
//
// Returns the standard deviation it divided by, BEFORE the constant case is
// clamped to 1 - so 0 means every one of the patch's values was the same, which
// for mel bands means the patch carried no signal at all (digital silence, or a
// constant). The caller uses that to leave such a patch out of the vote: the
// network answers a silent patch with some tempo, and that tempo is not a
// measurement of anything.
inline float patchInput(const float* frames, float* x) {
  double sum = 0.0;
  for (int t = 0; t < kPatchFrames; t++)
    for (int b = 0; b < kBands; b++) {
      const float v = frames[t * kBands + b];
      x[b * kPatchFrames + t] = v;
      sum += v;
    }
  const int n = kBands * kPatchFrames;
  const float mean = (float)(sum / n);
  double sos = 0.0;
  for (int i = 0; i < n; i++) { const double d = (double)x[i] - (double)mean; sos += d * d; }
  const float std_ = (float)std::sqrt(sos / n);
  const float by = std_ == 0.0f ? 1.0f : std_;
  for (int i = 0; i < n; i++) x[i] = (x[i] - mean) / by;
  return std_;
}

// The class most patches chose - the first to reach the top count on a tie,
// exactly as Essentia's TempoCNN majority vote walks its candidates in order.
// Returns the winning BPM; `agreement` gets the share of patches that chose it.
inline int majority(const std::vector<int>& local, double& agreement) {
  agreement = 0.0;
  if (local.empty()) return 0;
  int winner = local[0], votes = 0;
  std::vector<int> checked;
  for (size_t i = 0; i < local.size(); i++) {
    const int cand = local[i];
    bool seen = false;
    for (size_t j = 0; j < checked.size(); j++) if (checked[j] == cand) { seen = true; break; }
    if (seen) continue;
    int n = 0;
    for (size_t j = 0; j < local.size(); j++) if (local[j] == cand) n++;
    if (n > votes) { votes = n; winner = cand; }
    checked.push_back(cand);
  }
  agreement = (double)votes / (double)local.size();
  return winner;
}

// The reported tempo since output-x64.10 (2026-12-11): the class with the most
// evidence when every voting patch's whole distribution is added up. The
// majority above counts only each patch's single best class, so where the
// network is unsure the real tempo's patches scatter over its neighbors and one
// class the network falls back on, 155, wins with a handful of votes. Measured
// against that majority: within 4% of the published tempo on 633 against 626 of
// 698 Ballroom clips, 260 against 253 of 464 ISMIR 2004 and the same 47 of 60
// generated; on 190 full tracks, 18 move to the beat tracker's tempo and none
// moves away. `agreement` keeps its meaning: the share of patches whose own best
// class is the reported one, which can be small, or 0, where they scatter.
// The lowest of equal classes wins.
inline int strongest(const double* sum, const std::vector<int>& local, double& agreement) {
  agreement = 0.0;
  if (local.empty()) return 0;
  int best = 0;
  for (int c = 1; c < kClasses; c++) if (sum[c] > sum[best]) best = c;
  const int winner = best + kBpmOffset;
  int n = 0;
  for (size_t i = 0; i < local.size(); i++) if (local[i] == winner) n++;
  agreement = (double)n / (double)local.size();
  return winner;
}

// The octave relatives of the reported tempo (2026-12-09).
//
// The network is often right about the pulse and wrong about the octave, and no
// rule over its output picks the octave on one kind of music without breaking
// another (measured: a rule chosen on half of two test sets put right 0 of 95
// wrong-octave tracks in the other half). So nothing is chosen here. The
// reported tempo stays as it is, and beside it go the two facts a reader needs to
// compare across the octave: the tempo found at half and at double the reported
// one, and how much of the evidence each holds against the reported tempo's own.
//
// `sum` is the 256-class distribution summed over every voting patch (any
// scale - only ratios are taken). The window around a tempo is the classes
// within 4% of it, the tolerance tempo accuracy is conventionally scored at.
const double kRelativeWindow = 0.04;

// The evidence in the window around `bpm`, and the strongest class in it as a
// BPM. False when the whole window lies off the 30-285 scale; a window that
// only partly reaches the scale is taken for the part that does.
inline bool windowMass(const double* sum, double bpm, double& mass, int& peak) {
  int lo = (int)std::ceil(bpm * (1.0 - kRelativeWindow)) - kBpmOffset;
  int hi = (int)std::floor(bpm * (1.0 + kRelativeWindow)) - kBpmOffset;
  if (lo < 0) lo = 0;
  if (hi > kClasses - 1) hi = kClasses - 1;
  if (hi < lo) return false;
  mass = 0.0;
  int best = lo;
  for (int c = lo; c <= hi; c++) {
    mass += sum[c];
    if (sum[c] > sum[best]) best = c;
  }
  peak = best + kBpmOffset;
  return true;
}

// The relative at `mult` times the reported tempo (0.5 or 2): `bpm` is the
// strongest class in its window, `strength` its window's evidence divided by
// the reported tempo's window's. No threshold: a strength of 0.001 is written
// as 0.001, and whether that counts as support is the reader's decision, which
// it can change without analyzing the audio again. A strength can pass 1: the
// reported tempo is the strongest class, not the strongest window. False (nothing to write) when there is
// no reported tempo or the relative's window is off the scale.
inline bool relative(const double* sum, int tempo, double mult, int& bpm, double& strength) {
  double own = 0.0, mass = 0.0;
  int ownPeak = 0;
  if (tempo <= 0 || !windowMass(sum, (double)tempo, own, ownPeak) || own <= 0.0) return false;
  if (!windowMass(sum, tempo * mult, mass, bpm)) return false;
  strength = mass / own;
  return true;
}

} // namespace tempocnn
} // namespace essentia

#endif // ESSENTIA_TEMPOCNN_NET_H
