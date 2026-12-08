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
 * majority vote over patches with signal only, which is the production rule;
 * that the ALGORITHM gives what those pieces give; that the STREAMING form - the
 * one the extractor runs - gives the standard form's values bit for bit however
 * the scheduler chops the stream; and the same rule on a wholly silent signal
 * and on silence around this clip's music, where nothing or only part votes.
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

// Runs the STREAMING form - the one the extractor runs - over `signal`, with
// the scheduler handing it `producer` samples at a time. Reports whether it
// produced anything at all: a signal with nothing to vote on yields NO tokens,
// so the pool has neither key, and asking a Pool for a key it does not hold
// throws. That absence is the behaviour, not an error.
static bool streamOnce(const vector<Real>& signal, const string& model, int producer,
                       Real* tempo, Real* agreement) {
  Pool pool;
  streaming::VectorInput<Real>* in = new streaming::VectorInput<Real>(&signal);
  in->setAcquireSize(producer);
  streaming::Algorithm* a = streaming::AlgorithmFactory::create("TempoCNNNative", "model", model);
  in->output("data") >> a->input("signal");
  a->output("globalTempo") >> PC(pool, "tempo");
  a->output("agreement") >> PC(pool, "agreement");
  scheduler::Network network(in);
  network.run();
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
      const bool got = streamOnce(signal, model, producers[pi], &t, &g);
      ran++;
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
                       vector<int>& votes, int& silent) {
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
  }
}

// What the standard form says about `signal`: global tempo, agreement, the
// per-patch tempos it voted with, and how many patches it left out as silent.
static void standardOnce(const vector<Real>& signal, const string& model, Real* tempo,
                         Real* agreement, vector<Real>& local, int* silent) {
  standard::Algorithm* a = standard::AlgorithmFactory::create("TempoCNNNative", "model", model);
  vector<Real> probs;
  a->input("signal").set(signal);
  a->output("globalTempo").set(*tempo);
  a->output("agreement").set(*agreement);
  a->output("localTempo").set(local);
  a->output("localTempoProbabilities").set(probs);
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
    piecesVote(c.signal, net, votes, silent);
    const int patches = silent + (int)votes.size();
    printf("%s: %d patches, %d silent, %d voting\n", c.name, patches, silent, (int)votes.size());
    // the case is only worth anything if it really is the shape it claims
    check((silent > 0) == c.wantSilent && (!votes.empty()) == c.wantVotes,
          string(c.name) + ": the case has the silent and voting patches it is meant to have");

    double share = 0.0;
    const int voted = votes.empty() ? 0 : tempocnn::majority(votes, share);

    Real tempo = 0, agreement = 0;
    vector<Real> local;
    int algoSilent = 0;
    standardOnce(c.signal, model, &tempo, &agreement, local, &algoSilent);
    check(algoSilent == silent, string(c.name) + ": the algorithm leaves out exactly the patches with no signal");
    bool same = local.size() == votes.size();
    for (size_t i = 0; i < votes.size() && same; i++) if ((int)local[i] != votes[i]) same = false;
    check(same, string(c.name) + ": the algorithm votes with exactly the patches that carry signal, in order");
    check((int)tempo == voted, string(c.name) + ": the algorithm's tempo is the vote over patches with signal");
    if (!votes.empty())
      check(fabs((double)agreement - share) < 1e-6, string(c.name) + ": the agreement is that vote's share");

    for (int pi = 0; pi < 3; pi++) {
      const int producer = pi == 0 ? 4096 : (pi == 1 ? 997 : 1);
      Real st = 0, sa = 0;
      const bool got = streamOnce(c.signal, model, producer, &st, &sa);
      char what[200];
      if (votes.empty()) {
        sprintf(what, "%s: nothing votes, so the streaming form writes no keys (%d at a time)", c.name, producer);
        check(!got, what);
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
  const int voted = local.empty() ? 0 : tempocnn::majority(local, share);
  printf("vote: %d bpm, %.4f of %d voting patches\n", voted, share, (int)local.size());
  if (wantBpm >= 0) check(voted == wantBpm, "the vote is the reference's global tempo");

  // ---- the algorithm, which must give exactly what those pieces gave
  Real tempo = 0, agreement = 0;
  vector<Real> algoLocal;
  int algoSilent = 0;
  standardOnce(signal, model, &tempo, &agreement, algoLocal, &algoSilent);
  printf("the algorithm: %g bpm, agreement %.6f, over %u voting patches, %d without signal\n",
         (double)tempo, (double)agreement, (unsigned)algoLocal.size(), algoSilent);
  check(algoSilent == silentHere, "the algorithm leaves out exactly the patches with no signal");
  check(algoLocal.size() == local.size(), "the algorithm votes with one tempo per patch with signal");
  bool sameLocal = algoLocal.size() == local.size();
  for (size_t p = 0; p < local.size() && sameLocal; p++) if ((int)algoLocal[p] != local[p]) sameLocal = false;
  check(sameLocal, "the algorithm's per-patch tempos are the ones computed here");
  check((int)tempo == voted, "the algorithm's global tempo is the vote");
  if (!local.empty()) check(fabs((double)agreement - share) < 1e-6, "the algorithm's agreement is the vote's share");
  if (wantBpm >= 0) check((int)tempo == wantBpm, "the algorithm's global tempo is the reference's");

  // ---- the streaming form, which is what the extractor runs
  for (int c = 0; c < 3; c++) {
    const int producer = c == 0 ? 4096 : (c == 1 ? 997 : 1);
    Real st = 0.0, sa = 0.0;
    const bool got = streamOnce(signal, model, producer, &st, &sa);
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
