/*
 * truedat output-x64.9: TempoCNNNative against Essentia's own TensorFlow run.
 *
 * One clip per invocation, with the values essentia-tensorflow produced for it:
 * the mel frames TensorflowInputTempoCNN gave, every patch's 256 class
 * probabilities, and the tempo TempoCNN voted. The hard requirements are that
 * every patch picks the SAME class and the global tempo is the same number; the
 * mel and probability differences are printed and gated loosely, because the
 * network's arithmetic here is not TensorFlow's and never will be bit for bit.
 *
 *   essentia_test_tempocnn_native <s16|f32> <audio> <mel> <pred> <bpm> [model]
 *
 *     s16   16-bit signed little-endian mono at 11025 Hz; the sample Essentia
 *           sees is value / 32768 (tests/tempocnn/fixtures/*.s16)
 *     f32   float32 little-endian mono at 11025 Hz, already what Essentia sees
 *     <mel>   float32, frames x 40, as TensorflowInputTempoCNN emitted them
 *     <pred>  float32, patches x 256
 *     <bpm>   the global tempo TempoCNN voted, or -1 to not check it
 *     [model] default deeptemp
 *
 * What it checks, in order: the framing (one frame per reference frame), the
 * mel bands, every patch's whole distribution, the majority vote, that the
 * ALGORITHM gives what those pieces give, and that the STREAMING form - the one
 * the extractor runs - gives the standard form's values bit for bit however the
 * scheduler chops the stream.
 *
 * exit 0 = every check passed.
 */

#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>
#include <essentia/algorithmfactory.h>
#include <essentia/essentia.h>
#include <essentia/pool.h>
#include <essentia/scheduler/network.h>
#include <essentia/streaming/algorithms/poolstorage.h>
#include <essentia/streaming/algorithms/vectorinput.h>
#include "../algorithms/rhythm/tempocnnnative.h"

using namespace std;
using namespace essentia;

static int failures = 0;

static void check(bool ok, const string& what) {
  printf("%s %s\n", ok ? "PASS" : "FAIL", what.c_str());
  if (!ok) failures++;
}

// Whole little-endian float32 / int16 files. The extractor is built for x86,
// so the bytes are read straight into the native layout.
static bool readFile(const char* path, vector<unsigned char>& bytes) {
  FILE* f = fopen(path, "rb");
  if (!f) { printf("FAIL cannot open %s\n", path); failures++; return false; }
  fseek(f, 0, SEEK_END);
  long n = ftell(f);
  fseek(f, 0, SEEK_SET);
  bytes.resize((size_t)(n > 0 ? n : 0));
  size_t got = n > 0 ? fread(&bytes[0], 1, (size_t)n, f) : 0;
  fclose(f);
  if (n < 0 || got != bytes.size()) { printf("FAIL short read %s\n", path); failures++; return false; }
  return true;
}

static bool readFloats(const char* path, vector<float>& out) {
  vector<unsigned char> b;
  if (!readFile(path, b)) return false;
  if (b.size() % 4) { printf("FAIL %s is not whole float32\n", path); failures++; return false; }
  out.resize(b.size() / 4);
  if (!out.empty()) memcpy(&out[0], &b[0], b.size());
  return true;
}

static int argmax(const float* p, int n) {
  int best = 0;
  for (int i = 1; i < n; i++) if (p[i] > p[best]) best = i;
  return best;
}

int main(int argc, char* argv[]) {
  if (argc < 6) {
    printf("usage: %s <s16|f32> <audio> <mel> <pred> <bpm> [model]\n", argv[0]);
    return 2;
  }
  const string kind = argv[1];
  const char* audioPath = argv[2];
  const char* melPath = argv[3];
  const char* predPath = argv[4];
  const int wantBpm = atoi(argv[5]);
  const string model = argc > 6 ? argv[6] : "deeptemp";

  essentia::init();

  // ---- the audio, exactly as Essentia's loader would hand it over
  vector<Real> signal;
  if (kind == "s16") {
    vector<unsigned char> b;
    if (!readFile(audioPath, b)) return 1;
    const size_t n = b.size() / 2;
    signal.resize(n);
    for (size_t i = 0; i < n; i++) {
      short s;
      memcpy(&s, &b[2 * i], 2);
      signal[i] = (Real)((double)s / 32768.0);
    }
  }
  else if (kind == "f32") {
    vector<float> f;
    if (!readFloats(audioPath, f)) return 1;
    signal.assign(f.begin(), f.end());
  }
  else {
    printf("usage: the first argument is s16 or f32, not %s\n", kind.c_str());
    return 2;
  }
  printf("audio %s: %u samples (%.3f s at %g Hz), model %s\n", audioPath,
         (unsigned)signal.size(), signal.size() / tempocnn::kSampleRate,
         tempocnn::kSampleRate, model.c_str());

  vector<float> refMel, refPred;
  if (!readFloats(melPath, refMel) || !readFloats(predPath, refPred)) return 1;

  const int frames = tempocnn::frameCount((long long)signal.size());
  const int patches = tempocnn::patchCount(frames);
  printf("frames %d, patches %d; reference mel %u values, pred %u values\n",
         frames, patches, (unsigned)refMel.size(), (unsigned)refPred.size());
  const bool melSized = refMel.size() == (size_t)(frames * tempocnn::kBands);
  const bool predSized = refPred.size() == (size_t)(patches * tempocnn::kClasses);
  check(melSized, "the reference holds one mel frame per frame this build cuts");
  check(predSized, "the reference holds one prediction per patch this build runs");
  if (!melSized || !predSized) { essentia::shutdown(); return 1; }

  // ---- the framing and the mel front end, frame by frame
  vector<float> mel((size_t)(frames * tempocnn::kBands));
  {
    standard::Algorithm* melAlgo = standard::AlgorithmFactory::create("TensorflowInputTempoCNN");
    vector<Real> frame((size_t)tempocnn::kFrameSize), bands;
    double worst = 0.0, worstRel = 0.0;
    const long long n = (long long)signal.size();
    // FrameCutter's own walk, written out here rather than taken from the
    // algorithm: the frame count it reaches is then an independent check
    int k = 0, start = -(tempocnn::kFrameSize + 1) / 2;
    while ((long long)start < n && k < frames) {
      for (int i = 0; i < tempocnn::kFrameSize; i++) {
        const long long s = (long long)start + i;
        frame[(size_t)i] = (s >= 0 && s < n) ? signal[(size_t)s] : (Real)0.0;
      }
      melAlgo->input("frame").set(frame);
      melAlgo->output("bands").set(bands);
      melAlgo->compute();
      for (int b = 0; b < tempocnn::kBands; b++) {
        const double got = bands[(size_t)b], want = refMel[(size_t)(k * tempocnn::kBands + b)];
        mel[(size_t)(k * tempocnn::kBands + b)] = (float)got;
        const double d = fabs(got - want);
        if (d > worst) worst = d;
        // The mel bands run from 0 to about 3 and a great many of them are
        // exactly 0, so a relative difference says nothing near the bottom of
        // that range: the gate below is absolute, and this figure is reported
        // against a floor of 1 only to show the scale.
        const double scale = fabs(want) > 1.0 ? fabs(want) : 1.0;
        if (d / scale > worstRel) worstRel = d / scale;
      }
      k++;
      const bool last = standard::TempoCNNNative::isLastFrame(start, n);
      start += tempocnn::kHopSize;
      if (last) break;
    }
    delete melAlgo;
    printf("mel: largest difference %.3e absolute, %.3e relative, over %d frames\n", worst, worstRel, k);
    check(k == frames, "this build cuts as many frames as the reference");
    check(worst < 1e-5, "the mel bands are the reference's");
  }

  // ---- the network, patch by patch: the whole distribution, not just the winner
  tempocnn::Net net;
  if (!net.load(model)) {
    printf("FAIL %s\n", net.why().c_str());
    essentia::shutdown();
    return 1;
  }
  vector<int> local((size_t)patches);
  {
    vector<float> patch((size_t)(tempocnn::kBands * tempocnn::kPatchFrames));
    vector<float> probs((size_t)tempocnn::kClasses);
    double worst = 0.0;
    int classesMatched = 0;
    for (int p = 0; p < patches; p++) {
      tempocnn::patchInput(&mel[(size_t)(p * tempocnn::kPatchHop * tempocnn::kBands)], &patch[0]);
      net.predict(&patch[0], &probs[0]);
      const float* ref = &refPred[(size_t)(p * tempocnn::kClasses)];
      for (int c = 0; c < tempocnn::kClasses; c++) {
        const double d = fabs((double)probs[(size_t)c] - (double)ref[c]);
        if (d > worst) worst = d;
      }
      const int got = argmax(&probs[0], tempocnn::kClasses), want = argmax(ref, tempocnn::kClasses);
      local[(size_t)p] = got + tempocnn::kBpmOffset;
      if (got == want) classesMatched++;
      else printf("  patch %d: this build %d bpm, the reference %d bpm\n",
                  p, got + tempocnn::kBpmOffset, want + tempocnn::kBpmOffset);
    }
    printf("predictions: largest difference %.3e over %d values; %d of %d patches agree on the class\n",
           worst, patches * tempocnn::kClasses, classesMatched, patches);
    check(classesMatched == patches, "every patch picks the class the reference picked");
    check(worst < 1e-4, "the probabilities are the reference's");
  }

  // ---- the vote
  double share = 0.0;
  const int voted = patches ? tempocnn::majority(local, share) : 0;
  printf("vote: %d bpm, %.4f of %d patches\n", voted, share, patches);
  if (wantBpm >= 0) check(voted == wantBpm, "the vote is the reference's global tempo");

  // ---- the algorithm, which must give exactly what those pieces gave
  Real tempo = 0, agreement = 0;
  vector<Real> algoLocal, algoProbs;
  {
    standard::Algorithm* a = standard::AlgorithmFactory::create("TempoCNNNative", "model", model);
    a->input("signal").set(signal);
    a->output("globalTempo").set(tempo);
    a->output("agreement").set(agreement);
    a->output("localTempo").set(algoLocal);
    a->output("localTempoProbabilities").set(algoProbs);
    a->compute();
    delete a;
  }
  printf("the algorithm: %g bpm, agreement %.6f, over %u patches\n",
         (double)tempo, (double)agreement, (unsigned)algoLocal.size());
  check((int)algoLocal.size() == patches, "the algorithm runs one patch per patch");
  bool sameLocal = (int)algoLocal.size() == patches;
  for (int p = 0; p < patches && sameLocal; p++) if ((int)algoLocal[(size_t)p] != local[(size_t)p]) sameLocal = false;
  check(sameLocal, "the algorithm's per-patch tempos are the ones computed here");
  check((int)tempo == voted, "the algorithm's global tempo is the vote");
  check(fabs((double)agreement - share) < 1e-6, "the algorithm's agreement is the vote's share");
  if (wantBpm >= 0) check((int)tempo == wantBpm, "the algorithm's global tempo is the reference's");

  // ---- the streaming form, which is what the extractor runs
  for (int c = 0; c < 3; c++) {
    const int producer = c == 0 ? 4096 : (c == 1 ? 997 : 1);
    Pool pool;
    streaming::VectorInput<Real>* in = new streaming::VectorInput<Real>(&signal);
    in->setAcquireSize(producer);
    streaming::Algorithm* a = streaming::AlgorithmFactory::create("TempoCNNNative", "model", model);
    in->output("data") >> a->input("signal");
    a->output("globalTempo") >> PC(pool, "tempo");
    a->output("agreement") >> PC(pool, "agreement");
    scheduler::Network network(in);
    network.run();
    const Real st = pool.value<Real>("tempo"), sa = pool.value<Real>("agreement");
    char what[160];
    sprintf(what, "the streaming form gives the standard form's tempo and agreement, %d samples at a time", producer);
    const bool ok = memcmp(&st, &tempo, sizeof(Real)) == 0 && memcmp(&sa, &agreement, sizeof(Real)) == 0;
    check(ok, what);
    if (!ok)
      printf("  streaming %g bpm agreement %.6f, standard %g bpm agreement %.6f\n",
             (double)st, (double)sa, (double)tempo, (double)agreement);
  }

  essentia::shutdown();
  printf("%s: %d failure(s)\n", argv[0], failures);
  return failures ? 1 : 0;
}
