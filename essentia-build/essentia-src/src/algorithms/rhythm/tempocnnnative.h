/*
 * truedat x9 (output-x64.9): TempoCNN's tempo, computed without TensorFlow.
 *
 * Essentia ships TempoCNN as a wrapper around TensorflowPredictTempoCNN, which
 * needs libtensorflow; this build has none. The front end here is Essentia's
 * own, unchanged - FrameCutter's framing and TensorflowInputTempoCNN's mel
 * bands - and only the network is ours (src/essentia/utils/tempocnn_net.h), a
 * value-for-value port with the weights compiled in.
 *
 * Two forms, as elsewhere in Essentia:
 *   standard   the whole 11025 Hz mono signal at once (the native test's path)
 *   streaming  an accumulator: it keeps the frame being filled and the last 256
 *              mel frames, and runs each patch as it completes rather than
 *              holding the track. What it does keep per patch is that patch's
 *              tempo and winning probability, 8 bytes, so the one part that
 *              grows with length grows by about 4.8 KB an hour of audio - not
 *              nothing, which an earlier version of this comment claimed, but
 *              not a whole-track buffer either (found in review, 2026-12-08)
 * Both run the same framing and the same patches, from the same code.
 *
 * Beside the vote, both forms report the tempo's two octave relatives - what
 * the network found at half and at double the reported tempo, and how much of
 * its evidence each holds (2026-12-09). The reported tempo itself is untouched:
 * it is still the majority vote, the same number Essentia's TempoCNN gives.
 * This costs one 256-value sum, whatever the length of the audio.
 *
 * The framing is written out here rather than taken from Essentia's FrameCutter
 * for one reason beyond not needing the whole signal in hand: the STREAMING
 * FrameCutter adds noise to a silent frame by default ("silentFrames", default
 * "noise", with an unfixed seed), so a chain built on it answers silent audio
 * differently on every run. The standard FrameCutter has no such parameter, and
 * it is the standard one the reference values were made with. This frames the
 * audio exactly as the standard FrameCutter's defaults do - 1024 samples every
 * 512, the first centered on sample 0, the last the first whose center reaches
 * the end - and adds nothing.
 */

#ifndef ESSENTIA_TEMPOCNNNATIVE_H
#define ESSENTIA_TEMPOCNNNATIVE_H

#include "algorithm.h"
#include "algorithmfactory.h"
#include "tempocnn_net.h"

namespace essentia {
namespace standard {

class TempoCNNNative : public Algorithm {

 protected:
  Input<std::vector<Real> > _signal;
  Output<Real> _globalTempo;
  Output<Real> _agreement;
  Output<std::vector<Real> > _localTempo;
  Output<std::vector<Real> > _localTempoProbs;
  Output<Real> _halfTempo;
  Output<Real> _halfStrength;
  Output<Real> _doubleTempo;
  Output<Real> _doubleStrength;

  Algorithm* _melInput;             // TensorflowInputTempoCNN
  std::vector<Real> _frame;         // the frame handed to it
  std::vector<Real> _bands;         // its 40 mel bands

  tempocnn::Net _net;
  std::string _model;

  // the frames a patch still needs, oldest first, 40 values each
  std::vector<Real> _mel;
  int _melFrames;                   // frames held in _mel
  int _melBase;                     // stream index of the first frame in _mel
  int _nextPatch;                   // the next patch to run
  int _silentPatches;               // patches left out of the vote for carrying no signal
  std::vector<int> _local;          // each VOTING patch's tempo, in BPM
  std::vector<Real> _localProbs;    // and the probability it won with
  std::vector<double> _sum;         // every VOTING patch's 256 probabilities, added up
  std::vector<float> _patch;        // one patch's standardized network input
  std::vector<float> _probs;        // one patch's 256 class probabilities

 public:
  TempoCNNNative();
  ~TempoCNNNative();

  void declareParameters() {
    declareParameter("model", "the TempoCNN model to run, of those this build carries", "{deeptemp,deepsquare}", "deeptemp");
  }

  void configure();
  void compute();
  void reset();

  static const char* name;
  static const char* category;
  static const char* description;

  // The streaming form drives these; the standard form's compute() is the same
  // three calls over a whole signal, so the two cannot come to frame or patch
  // the audio differently.
  //
  // One analysis frame of kFrameSize samples (zero-padded by the caller at the
  // ends, as FrameCutter does): its mel bands go into the patch ring, and every
  // patch the new frame completes is run.
  void pushFrame(const std::vector<Real>& frame);
  // Everything the frames produced: the majority tempo and its support. The
  // tempo is 0 and the lists empty when there was nothing to vote on - the
  // audio was shorter than one patch, or no patch carried signal.
  void finish(Real& globalTempo, Real& agreement,
              std::vector<Real>& localTempo, std::vector<Real>& localTempoProbs);
  // The reported tempo's relative at `mult` times it (0.5 or 2), after finish():
  // the strongest tempo within 4% of that, and its evidence against the reported
  // tempo's own (tempocnn::relative - no threshold, nothing chosen). False, and
  // both left at 0, when nothing voted or the relative is off the 30-285 scale.
  bool relative(double mult, Real& tempo, Real& strength) const;
  // How many patches ran, and how many of those carried no signal and so did
  // not vote (both only meaningful after finish()).
  int patchesRun() const { return _nextPatch; }
  int silentPatches() const { return _silentPatches; }
  // How many frames a signal of this length has, and where frame k starts.
  static int frameCount(long long samples) { return tempocnn::frameCount(samples); }
  static int frameStart(int k) { return k * tempocnn::kHopSize - (tempocnn::kFrameSize + 1) / 2; }
  // FrameCutter's own stop rule: the frame at this start is the last one.
  static bool isLastFrame(int start, long long samples) {
    return start + tempocnn::kFrameSize > samples && start + tempocnn::kFrameSize / 2 >= samples;
  }
};

} // namespace standard
} // namespace essentia

#include "accumulatoralgorithm.h"

namespace essentia {
namespace streaming {

class TempoCNNNative : public AccumulatorAlgorithm {

 protected:
  Sink<Real> _signal;
  Source<Real> _globalTempo;
  Source<Real> _agreement;
  Source<Real> _halfTempo;
  Source<Real> _halfStrength;
  Source<Real> _doubleTempo;
  Source<Real> _doubleStrength;

  standard::TempoCNNNative* _algo;

  std::vector<Real> _pending;   // samples not yet consumed by a frame
  long long _base;              // stream index of _pending[0]
  long long _total;             // samples seen
  int _nextStart;               // where the next frame begins (starts at -frameSize/2)
  bool _done;                   // the last frame has been handed over
  std::vector<Real> _frame;

 public:
  TempoCNNNative();
  ~TempoCNNNative();

  void declareParameters() {
    declareParameter("model", "the TempoCNN model to run, of those this build carries", "{deeptemp,deepsquare}", "deeptemp");
  }

  void configure();
  void reset();
  void consume();
  void finalProduce();

  static const char* name;
  static const char* category;
  static const char* description;

 protected:
  // Builds the frame starting at _nextStart out of _pending (zeros outside the
  // audio), hands it over, and steps _nextStart on. `atEnd` tells it the stream
  // is complete, so it may zero-pad the tail and stop at the last frame.
  void emitFrame(bool atEnd);
};

} // namespace streaming
} // namespace essentia

#endif // ESSENTIA_TEMPOCNNNATIVE_H
