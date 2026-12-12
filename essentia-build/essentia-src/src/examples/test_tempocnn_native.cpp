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
 * What it checks, in order: the streaming buffer at every length boundary
 * (no fixture needed); the framing (one frame per reference frame); the mel
 * bands; every patch's whole distribution, for patches with signal; the
 * majority over patches with signal only, which Essentia reports, and the strongest
 * class of the summed distributions, which is the production rule since output-x64.10;
 * that the ALGORITHM gives what those pieces give; that the STREAMING form - the
 * one the extractor runs - gives the standard form's values bit for bit however
 * the scheduler chops the stream; and the same rule on a wholly silent signal
 * and on silence around this clip's music, where nothing or only part votes.
 *
 * exit 0 = every check passed.
 */

#include <algorithm>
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

// Runs the STREAMING form - the one the extractor runs - over `signal`, with
// the scheduler handing it `producer` samples at a time. Reports whether it
// produced anything at all: a signal with nothing to vote on yields NO tokens,
// so the pool has neither key, and asking a Pool for a key it does not hold
// throws. That absence is the behaviour, not an error.
//
// `rel`, when given, gets the octave relatives as the pool holds them: half
// tempo, half strength, double tempo, double strength - a relative the stream
// produced no tokens for (off the scale) is left at 0. `has`, when given, says
// for the same four whether the pool HOLDS the key: a relative written as 0 and
// a relative not written read the same through `rel`, and only the second is
// right, so the checks on absence go by `has`.
static bool streamOnce(const vector<Real>& signal, const string& model, int producer,
                       Real* tempo, Real* agreement, Real* rel = 0, bool* has = 0) {
  Pool pool;
  streaming::VectorInput<Real>* in = new streaming::VectorInput<Real>(&signal);
  in->setAcquireSize(producer);
  streaming::Algorithm* a = streaming::AlgorithmFactory::create("TempoCNNNative", "model", model);
  in->output("data") >> a->input("signal");
  a->output("globalTempo") >> PC(pool, "tempo");
  a->output("agreement") >> PC(pool, "agreement");
  a->output("halfTempo") >> PC(pool, "half");
  a->output("halfStrength") >> PC(pool, "halfStrength");
  a->output("doubleTempo") >> PC(pool, "double");
  a->output("doubleStrength") >> PC(pool, "doubleStrength");
  scheduler::Network network(in);
  network.run();
  if (rel) {
    static const char* keys[4] = { "half", "halfStrength", "double", "doubleStrength" };
    for (int i = 0; i < 4; i++) rel[i] = pool.contains<Real>(keys[i]) ? pool.value<Real>(keys[i]) : (Real)0.0;
  }
  if (has) {
    static const char* keys[4] = { "half", "halfStrength", "double", "doubleStrength" };
    for (int i = 0; i < 4; i++) has[i] = pool.contains<Real>(keys[i]);
  }
  if (!pool.contains<Real>("tempo")) return false;
  *tempo = pool.value<Real>("tempo");
  *agreement = pool.value<Real>("agreement");
  return true;
}

// The buffer boundaries. The streaming form keeps only the samples a later
// frame can still reach and discards the rest, and at the final PADDED frame
// the discard position runs past the end of the audio - so a length that is
// not a whole number of hops is what gets the bookkeeping wrong.
//
// Before the fix of 2026-12-08, every length that is a POSITIVE NON-MULTIPLE
// of 512 asked the discard for more samples than were held (by 1 to 511; a
// 176,400-sample fixture held 272 and asked for 512). A length of 0 and the
// exact multiples of 512 were always correct - at a multiple the discard lands
// exactly on end(), which is legal. It survived because the vector was never
// read again before destruction, so no byte outside the allocation was ever
// touched and AddressSanitizer had nothing to report. A checked-iterator build
// does catch it: run this binary built with -D_GLIBCXX_DEBUG.
static void boundaries(const string& model) {
  static const int lengths[] = {0, 1, 2, 511, 512, 513, 1000, 1024, 1025,
                                11025, 44100, 176400, 176399};
  static const int producers[] = {1, 997, 4096};
  const int np = (int)(sizeof(producers) / sizeof(producers[0]));
  int ran = 0, bad = 0;
  for (size_t li = 0; li < sizeof(lengths) / sizeof(lengths[0]); li++) {
    const int n = lengths[li];
    // a sine, so no patch is constant and nothing here depends on the model
    vector<Real> signal((size_t)n);
    for (int i = 0; i < n; i++) signal[(size_t)i] = (Real)(0.5 * sin(i * 0.01));
    // Under one patch there is nothing to vote on, so no keys. The threshold is
    // asked of the same functions the algorithm uses rather than written out
    // here, so this cannot disagree with the thing it is testing.
    const bool want = tempocnn::patchCount(tempocnn::frameCount(n)) > 0;
    Real t0 = 0.0, g0 = 0.0;
    for (int pi = 0; pi < np; pi++) {
      Real t = 0.0, g = 0.0;
      bool has[4] = { false, false, false, false };
      const bool got = streamOnce(signal, model, producers[pi], &t, &g, 0, has);
      ran++;
      if ((!got && (has[0] || has[1] || has[2] || has[3])) || has[0] != has[1] || has[2] != has[3]) {
        char what[200];
        sprintf(what, "%d samples %d at a time: relative keys half %d/%d double %d/%d %s", n, producers[pi],
                (int)has[0], (int)has[1], (int)has[2], (int)has[3],
                got ? "- a relative's tempo and strength are written together or not at all"
                    : "with no tempo - nothing votes, so no relative key may exist");
        check(false, what);
        bad++;
      }
      if (got != want) {
        char what[160];
        sprintf(what, "%d samples %d at a time: %s", n, producers[pi],
                want ? "a tempo was expected" : "no patch, so no tempo");
        check(false, what);
        bad++;
        continue;
      }
      // The property the bookkeeping has to preserve: how the scheduler chops
      // the stream cannot change the answer. Which samples each frame is built
      // from depends on the discard being right, so a buffer bug shows up here
      // as two chunk sizes disagreeing.
      if (pi == 0) { t0 = t; g0 = g; }
      else if (got && (memcmp(&t, &t0, sizeof(Real)) != 0 || memcmp(&g, &g0, sizeof(Real)) != 0)) {
        char what[200];
        sprintf(what, "%d samples: %d at a time gives %g bpm / %.6f, but %d at a time gave %g bpm / %.6f",
                n, producers[pi], (double)t, (double)g, producers[0], (double)t0, (double)g0);
        check(false, what);
        bad++;
      }
    }
  }
  char what[200];
  sprintf(what, "the streaming buffer holds up at every boundary: %d length and chunk combinations, "
                "every voting length the same answer however the stream is chopped", ran);
  check(bad == 0, what);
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

// This build's framing and mel front end over `signal`: FrameCutter's walk
// written out here rather than taken from the algorithm (so the frame count it
// reaches is an independent check), each frame through TensorflowInputTempoCNN.
// Returns the frames cut.
static int melOf(const vector<Real>& signal, vector<float>& mel) {
  const long long n = (long long)signal.size();
  const int frames = tempocnn::frameCount(n);
  mel.assign((size_t)(frames * tempocnn::kBands), 0.0f);
  standard::Algorithm* melAlgo = standard::AlgorithmFactory::create("TensorflowInputTempoCNN");
  vector<Real> frame((size_t)tempocnn::kFrameSize), bands;
  int k = 0, start = -(tempocnn::kFrameSize + 1) / 2;
  while ((long long)start < n && k < frames) {
    for (int i = 0; i < tempocnn::kFrameSize; i++) {
      const long long s = (long long)start + i;
      frame[(size_t)i] = (s >= 0 && s < n) ? signal[(size_t)s] : (Real)0.0;
    }
    melAlgo->input("frame").set(frame);
    melAlgo->output("bands").set(bands);
    melAlgo->compute();
    for (int b = 0; b < tempocnn::kBands; b++) mel[(size_t)(k * tempocnn::kBands + b)] = (float)bands[(size_t)b];
    k++;
    const bool last = standard::TempoCNNNative::isLastFrame(start, n);
    start += tempocnn::kHopSize;
    if (last) break;
  }
  delete melAlgo;
  return k;
}

// The PRODUCTION RULE, computed from the pieces rather than taken from the
// algorithm under test: this build's mel, each patch standardized and run
// through the network - except a patch whose 10,240 mel values are all equal
// (no signal at all), which does not vote. `votes` gets one tempo per voting
// patch, in order; `silent` counts the rest.
static void piecesVote(const vector<Real>& signal, tempocnn::Net& net,
                       vector<int>& votes, int& silent, vector<double>& sum) {
  sum.assign((size_t)tempocnn::kClasses, 0.0);
  vector<float> mel;
  const int frames = melOf(signal, mel);
  const int patches = tempocnn::patchCount(frames);
  vector<float> patch((size_t)(tempocnn::kBands * tempocnn::kPatchFrames));
  vector<float> probs((size_t)tempocnn::kClasses);
  votes.clear();
  silent = 0;
  for (int p = 0; p < patches; p++) {
    const float spread = tempocnn::patchInput(&mel[(size_t)(p * tempocnn::kPatchHop * tempocnn::kBands)], &patch[0]);
    if (spread == 0.0f) { silent++; continue; }
    net.predict(&patch[0], &probs[0]);
    votes.push_back(argmax(&probs[0], tempocnn::kClasses) + tempocnn::kBpmOffset);
    for (int c = 0; c < tempocnn::kClasses; c++) sum[(size_t)c] += (double)probs[(size_t)c];
  }
}

// The strongest class of a summed distribution, the lowest of equals: the production
// rule since output-x64.10, worked out here rather than through tempocnn::strongest.
static int argmaxOf(const vector<double>& sum) {
  return (int)(std::max_element(sum.begin(), sum.end()) - sum.begin());
}

// What the standard form says about `signal`: global tempo, agreement, the
// per-patch tempos it voted with, and how many patches it left out as silent.
// `rel`, when given, gets its octave relatives: half tempo, half strength,
// double tempo, double strength (0 where there is none).
static void standardOnce(const vector<Real>& signal, const string& model, Real* tempo,
                         Real* agreement, vector<Real>& local, int* silent, Real* rel = 0) {
  standard::Algorithm* a = standard::AlgorithmFactory::create("TempoCNNNative", "model", model);
  vector<Real> probs;
  Real unused[4] = { 0, 0, 0, 0 };
  if (!rel) rel = unused;
  a->input("signal").set(signal);
  a->output("globalTempo").set(*tempo);
  a->output("agreement").set(*agreement);
  a->output("localTempo").set(local);
  a->output("localTempoProbabilities").set(probs);
  a->output("halfTempo").set(rel[0]);
  a->output("halfStrength").set(rel[1]);
  a->output("doubleTempo").set(rel[2]);
  a->output("doubleStrength").set(rel[3]);
  a->compute();
  standard::TempoCNNNative* t = dynamic_cast<standard::TempoCNNNative*>(a);
  *silent = t ? t->silentPatches() : -1;
  delete a;
}

// Silence, which the production rule leaves out of the vote. There is no
// TensorFlow reference to compare these against and there cannot be one:
// Essentia's own TempoCNN frames through a FrameCutter that replaces silent
// frames with fresh unseeded noise, so its answer on silence differs run to
// run. What can be checked is that the ALGORITHM and its STREAMING form follow
// the rule exactly as the pieces do - including saying nothing when nothing
// votes. (The extractor never hands a wholly silent file to this branch - it
// refuses one at replay gain, as .8 does - but the algorithm must not depend on
// that.)
static void silenceCases(const string& model, tempocnn::Net& net, const vector<Real>& music) {
  struct Case { const char* name; vector<Real> signal; bool wantSilent, wantVotes; };
  vector<Case> cases;
  // ~18 s of digital silence: two whole patches, neither with any signal
  cases.push_back(Case());
  cases.back().name = "wholly silent";
  cases.back().signal.assign(200000, (Real)0.0);
  cases.back().wantSilent = true; cases.back().wantVotes = false;
  // ~27 s of silence, the music, ~27 s of silence: whole silent patches at both
  // ends, patches with signal in the middle, and patches straddling the joins -
  // partly silent, so NOT constant, so they DO vote (the rule is "no signal at
  // all", not a silence detector)
  cases.push_back(Case());
  cases.back().name = "silence, music, silence";
  cases.back().signal.assign(300000, (Real)0.0);
  cases.back().signal.insert(cases.back().signal.end(), music.begin(), music.end());
  cases.back().signal.insert(cases.back().signal.end(), (size_t)300000, (Real)0.0);
  cases.back().wantSilent = true; cases.back().wantVotes = true;

  for (size_t ci = 0; ci < cases.size(); ci++) {
    const Case& c = cases[ci];
    vector<int> votes;
    int silent = 0;
    vector<double> sum;
    piecesVote(c.signal, net, votes, silent, sum);
    const int patches = silent + (int)votes.size();
    printf("%s: %d patches, %d silent, %d voting\n", c.name, patches, silent, (int)votes.size());
    // the case is only worth anything if it really is the shape it claims
    check((silent > 0) == c.wantSilent && (!votes.empty()) == c.wantVotes,
          string(c.name) + ": the case has the silent and voting patches it is meant to have");

    double share = 0.0;
    const int voted = votes.empty() ? 0 : argmaxOf(sum) + tempocnn::kBpmOffset;
    if (!votes.empty()) share = (double)std::count(votes.begin(), votes.end(), voted) / (double)votes.size();

    Real tempo = 0, agreement = 0;
    vector<Real> local;
    int algoSilent = 0;
    standardOnce(c.signal, model, &tempo, &agreement, local, &algoSilent);
    check(algoSilent == silent, string(c.name) + ": the algorithm leaves out exactly the patches with no signal");
    bool same = local.size() == votes.size();
    for (size_t i = 0; i < votes.size() && same; i++) if ((int)local[i] != votes[i]) same = false;
    check(same, string(c.name) + ": the algorithm votes with exactly the patches that carry signal, in order");
    check((int)tempo == voted, string(c.name) + ": the algorithm's tempo is the strongest class of the summed distributions of the patches with signal");
    if (!votes.empty())
      check(fabs((double)agreement - share) < 1e-6, string(c.name) + ": the agreement is the share of patches whose own best class it is");

    for (int pi = 0; pi < 3; pi++) {
      const int producer = pi == 0 ? 4096 : (pi == 1 ? 997 : 1);
      Real st = 0, sa = 0;
      bool has[4] = { false, false, false, false };
      const bool got = streamOnce(c.signal, model, producer, &st, &sa, 0, has);
      char what[200];
      sprintf(what, "%s: a relative's tempo and strength are written together or not at all (%d at a time)", c.name, producer);
      check(has[0] == has[1] && has[2] == has[3], what);
      if (votes.empty()) {
        sprintf(what, "%s: nothing votes, so the streaming form writes no keys (%d at a time)", c.name, producer);
        check(!got, what);
        sprintf(what, "%s: nothing votes, so none of the four relative keys exists (%d at a time)", c.name, producer);
        check(!has[0] && !has[1] && !has[2] && !has[3], what);
      }
      else {
        sprintf(what, "%s: the streaming form gives the standard form's answer (%d at a time)", c.name, producer);
        check(got && memcmp(&st, &tempo, sizeof(Real)) == 0 && memcmp(&sa, &agreement, sizeof(Real)) == 0, what);
      }
    }
  }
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

  // ---- the streaming buffer's boundaries, before anything that needs a file:
  // a length that is not a whole number of hops is where the bookkeeping used
  // to run past the end of its own buffer
  boundaries(model);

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
  vector<float> mel;
  {
    const int k = melOf(signal, mel);
    double worst = 0.0, worstRel = 0.0;
    for (size_t i = 0; i < mel.size() && i < refMel.size(); i++) {
      const double got = mel[i], want = refMel[i];
      const double d = fabs(got - want);
      if (d > worst) worst = d;
      // The mel bands run from 0 to about 3 and a great many of them are
      // exactly 0, so a relative difference says nothing near the bottom of
      // that range: the gate below is absolute, and this figure is reported
      // against a floor of 1 only to show the scale.
      const double scale = fabs(want) > 1.0 ? fabs(want) : 1.0;
      if (d / scale > worstRel) worstRel = d / scale;
    }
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
  // Two different questions, kept apart (found in review, 2026-12-08: this
  // section used to let every patch vote, which is not the production rule):
  //   NETWORK PARITY - does this network give Essentia's distribution for the
  //     same input? Asked of every patch whose input IS the reference's input.
  //     A patch with no signal is not one: Essentia's FrameCutter fed its
  //     network fresh noise there, this build's mel is constant, so a mismatch
  //     would say nothing about the network. Those are reported, not compared.
  //   THE VOTE - the production rule: only patches with signal vote.
  vector<int> local;              // the voting patches' tempos, in order
  int silentHere = 0;
  // the REFERENCE's distributions over the patches with signal, added up: what
  // the octave relatives are checked against further down
  vector<double> refSum((size_t)tempocnn::kClasses, 0.0);
  {
    vector<float> patch((size_t)(tempocnn::kBands * tempocnn::kPatchFrames));
    vector<float> probs((size_t)tempocnn::kClasses);
    double worst = 0.0;
    int classesMatched = 0, compared = 0;
    for (int p = 0; p < patches; p++) {
      const float spread = tempocnn::patchInput(&mel[(size_t)(p * tempocnn::kPatchHop * tempocnn::kBands)], &patch[0]);
      net.predict(&patch[0], &probs[0]);
      const float* ref = &refPred[(size_t)(p * tempocnn::kClasses)];
      const int got = argmax(&probs[0], tempocnn::kClasses), want = argmax(ref, tempocnn::kClasses);
      if (spread == 0.0f) {
        silentHere++;
        printf("  patch %d: no signal - not compared, and it does not vote (this build %d bpm, the reference %d bpm)\n",
               p, got + tempocnn::kBpmOffset, want + tempocnn::kBpmOffset);
        continue;
      }
      compared++;
      for (int c = 0; c < tempocnn::kClasses; c++) {
        const double d = fabs((double)probs[(size_t)c] - (double)ref[c]);
        if (d > worst) worst = d;
        refSum[(size_t)c] += (double)ref[c];
      }
      local.push_back(got + tempocnn::kBpmOffset);
      if (got == want) classesMatched++;
      else printf("  patch %d: this build %d bpm, the reference %d bpm\n",
                  p, got + tempocnn::kBpmOffset, want + tempocnn::kBpmOffset);
    }
    printf("predictions: largest difference %.3e over %d patches with signal; %d of them agree on the class; "
           "%d without signal\n", worst, compared, classesMatched, silentHere);
    check(classesMatched == compared, "every patch with signal picks the class the reference picked");
    check(worst < 1e-4, "the probabilities are the reference's");
  }

  // ---- the vote, over the patches with signal only
  double share = 0.0;
  // Essentia's TempoCNN counts each patch's best class; that count still has to be
  // the reference's, as a check on the patches. The tempo reported since
  // output-x64.10 is the strongest class of the REFERENCE's distributions added up.
  double majorityShare = 0.0;
  const int counted = local.empty() ? 0 : tempocnn::majority(local, majorityShare);
  const int voted = local.empty() ? 0 : argmaxOf(refSum) + tempocnn::kBpmOffset;
  if (!local.empty()) share = (double)std::count(local.begin(), local.end(), voted) / (double)local.size();
  printf("majority: %d bpm, %.4f; strongest summed class: %d bpm, %.4f; %d voting patches\n",
         counted, majorityShare, voted, share, (int)local.size());
  if (wantBpm >= 0) check(counted == wantBpm, "the majority over these patches is the reference's global tempo");

  // ---- the algorithm, which must give exactly what those pieces gave
  Real tempo = 0, agreement = 0;
  Real rel[4] = { 0, 0, 0, 0 };
  vector<Real> algoLocal;
  int algoSilent = 0;
  standardOnce(signal, model, &tempo, &agreement, algoLocal, &algoSilent, rel);
  printf("the algorithm: %g bpm, agreement %.6f, over %u voting patches, %d without signal\n",
         (double)tempo, (double)agreement, (unsigned)algoLocal.size(), algoSilent);
  check(algoSilent == silentHere, "the algorithm leaves out exactly the patches with no signal");
  check(algoLocal.size() == local.size(), "the algorithm votes with one tempo per patch with signal");
  bool sameLocal = algoLocal.size() == local.size();
  for (size_t p = 0; p < local.size() && sameLocal; p++) if ((int)algoLocal[p] != local[p]) sameLocal = false;
  check(sameLocal, "the algorithm's per-patch tempos are the ones computed here");
  check((int)tempo == voted, "the algorithm's global tempo is the strongest class of the reference's summed distributions");
  if (!local.empty()) check(fabs((double)agreement - share) < 1e-6, "the algorithm's agreement is the share of patches whose own best class it is");

  // ---- the octave relatives, against the REFERENCE's distributions. Worked out
  // here class by class from the definition (a class belongs to a tempo's window
  // when it is within 4% of it), not through tempocnn::relative.
  for (int side = 0; side < 2 && !local.empty(); side++) {
    const double mult = side == 0 ? 0.5 : 2.0;
    const char* which = side == 0 ? "half" : "double";
    const double target = voted * mult;
    double own = 0.0, mass = 0.0;
    int peak = -1;
    for (int c = 0; c < tempocnn::kClasses; c++) {
      const double bpm = (double)(c + tempocnn::kBpmOffset);
      if (fabs(bpm - voted) <= 0.04 * voted) own += refSum[(size_t)c];
      if (fabs(bpm - target) <= 0.04 * target) {
        mass += refSum[(size_t)c];
        if (peak < 0 || refSum[(size_t)c] > refSum[(size_t)peak]) peak = c;
      }
    }
    const Real gotTempo = rel[side * 2], gotStrength = rel[side * 2 + 1];
    char what[200];
    if (peak < 0) {
      printf("%s of %d bpm is off the scale: no relative\n", which, voted);
      sprintf(what, "the %s relative is absent when it is off the scale", which);
      check(gotTempo == (Real)0.0 && gotStrength == (Real)0.0, what);
      continue;
    }
    const double want = mass / own;
    printf("%s of %d bpm: the reference has %d bpm at strength %.6f; the algorithm %g bpm at %.6f\n",
           which, voted, peak + tempocnn::kBpmOffset, want, (double)gotTempo, (double)gotStrength);
    sprintf(what, "the %s relative's tempo is the strongest class of the reference's window", which);
    check((int)gotTempo == peak + tempocnn::kBpmOffset, what);
    sprintf(what, "the %s relative's strength is the reference's", which);
    check(fabs((double)gotStrength - want) <= 1e-3 * (want > 1.0 ? want : 1.0), what);
  }

  // ---- the streaming form, which is what the extractor runs
  for (int c = 0; c < 3; c++) {
    const int producer = c == 0 ? 4096 : (c == 1 ? 997 : 1);
    Real st = 0.0, sa = 0.0;
    Real srel[4] = { 0, 0, 0, 0 };
    bool shas[4] = { false, false, false, false };
    const bool got = streamOnce(signal, model, producer, &st, &sa, srel, shas);
    for (int side = 0; side < 2; side++) {
      // the standard form says "no such relative" with a zero tempo; the
      // streaming form has to say it by writing neither key, never a zero
      const bool want = rel[side * 2] != (Real)0.0;
      char whatHas[220];
      sprintf(whatHas, "the streaming form %s the %s relative's two keys, %d samples at a time",
              want ? "writes both of" : "writes neither of", side == 0 ? "half" : "double", producer);
      check(shas[side * 2] == want && shas[side * 2 + 1] == want, whatHas);
    }
    {
      char whatRel[200];
      sprintf(whatRel, "the streaming form gives the standard form's octave relatives, and none where it has none, %d samples at a time", producer);
      check(memcmp(srel, rel, sizeof(rel)) == 0, whatRel);
      if (memcmp(srel, rel, sizeof(rel)) != 0)
        printf("  streaming half %g at %.6f, double %g at %.6f; standard half %g at %.6f, double %g at %.6f\n",
               (double)srel[0], (double)srel[1], (double)srel[2], (double)srel[3],
               (double)rel[0], (double)rel[1], (double)rel[2], (double)rel[3]);
    }
    char what[160];
    sprintf(what, "the streaming form gives the standard form's tempo and agreement, %d samples at a time", producer);
    // The standard form says "nothing to vote on" with a zero tempo; the
    // streaming form says it by producing no tokens at all, so the pool has
    // neither key. Those are the same answer in the two forms' own terms - and
    // whether there is anything to vote on is decided by the patches WITH
    // SIGNAL, not by how many patches there are.
    const bool ok = local.empty()
        ? !got
        : got && memcmp(&st, &tempo, sizeof(Real)) == 0 && memcmp(&sa, &agreement, sizeof(Real)) == 0;
    check(ok, what);
    if (!ok) {
      if (got) printf("  streaming %g bpm agreement %.6f, standard %g bpm agreement %.6f\n",
                      (double)st, (double)sa, (double)tempo, (double)agreement);
      else     printf("  streaming produced no keys, standard %g bpm agreement %.6f\n",
                      (double)tempo, (double)agreement);
    }
  }

  // ---- silence: wholly silent, and silence around this clip's music
  silenceCases(model, net, signal);

  essentia::shutdown();
  printf("%s: %d failure(s)\n", argv[0], failures);
  return failures ? 1 : 0;
}
