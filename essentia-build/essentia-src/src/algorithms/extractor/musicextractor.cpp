/*
 * Copyright (C) 2006-2021  Music Technology Group - Universitat Pompeu Fabra
 *
 * This file is part of Essentia
 *
 * Essentia is free software: you can redistribute it and/or modify it under
 * the terms of the GNU Affero General Public License as published by the Free
 * Software Foundation (FSF), either version 3 of the License, or (at your
 * option) any later version.
 *
 * This program is distributed in the hope that it will be useful, but WITHOUT
 * ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS
 * FOR A PARTICULAR PURPOSE.  See the GNU General Public License for more
 * details.
 *
 * You should have received a copy of the Affero GNU General Public License
 * version 3 along with this program.  If not, see http://www.gnu.org/licenses/
 */

#include "musicextractor.h"
#include "extractor_music/tagwhitelist.h"
#include "extractor_music/x6options.h"
#include "x6profile.h"
#include "audioloader_spool.h"
#include "tempocnn_net.h"
#include "devnull.h"
#include <sstream>

using namespace std;

namespace essentia {
namespace standard {

const char* MusicExtractor::name = "MusicExtractor";
const char* MusicExtractor::category = "Extractors";
const char* MusicExtractor::description = DOC("This algorithm is a wrapper for Music Extractor. See documentation for 'essentia_streaming_extractor_music'.");


MusicExtractor::MusicExtractor() {
  declareInput(_audiofile, "filename", "the input audiofile");
  declareOutput(_resultsStats, "results", "Analysis results pool with across-frames statistics");
  declareOutput(_resultsFrames, "resultsFrames", "Analysis results pool with computed frame values");
}


MusicExtractor::~MusicExtractor() {
  if (options.value<Real>("highlevel.compute")) {
#if HAVE_GAIA2
    if (_svms) delete _svms;
#endif  
  }
}


void MusicExtractor::reset() {}


void MusicExtractor::configure() {

  downmix = "mix";

  analysisSampleRate = parameter("analysisSampleRate").toReal();
  startTime = parameter("startTime").toReal();
  endTime = parameter("endTime").toReal();
  requireMbid = parameter("requireMbid").toBool();

  lowlevelFrameSize = parameter("lowlevelFrameSize").toInt();
  lowlevelHopSize = parameter("lowlevelHopSize").toInt();
  lowlevelZeroPadding = parameter("lowlevelZeroPadding").toInt();
  lowlevelSilentFrames = parameter("lowlevelSilentFrames").toLower();
  lowlevelWindowType = parameter("lowlevelWindowType").toLower();

  tonalFrameSize = parameter("tonalFrameSize").toInt();
  tonalHopSize = parameter("tonalHopSize").toInt();
  tonalZeroPadding = parameter("tonalZeroPadding").toInt();
  tonalSilentFrames = parameter("tonalSilentFrames").toLower();
  tonalWindowType = parameter("tonalWindowType").toLower();

  loudnessFrameSize = parameter("loudnessFrameSize").toInt();
  loudnessHopSize = parameter("loudnessHopSize").toInt();
  //loudnessSilentFrames = parameter("loudnessSilentFrames").toLower();
  //loudnessWindowType = parameter("loudnessWindowType").toLower();

  rhythmMethod = parameter("rhythmMethod").toLower();
  rhythmMinTempo = parameter("rhythmMinTempo").toInt();
  rhythmMaxTempo = parameter("rhythmMaxTempo").toInt();

  lowlevelStats = parameter("lowlevelStats").toVectorString();
  tonalStats = parameter("tonalStats").toVectorString();
  rhythmStats = parameter("rhythmStats").toVectorString();
  mfccStats = parameter("mfccStats").toVectorString();
  gfccStats = parameter("gfccStats").toVectorString();
  
#if HAVE_LIBCHROMAPRINT
  chromaprintCompute = parameter("chromaprintCompute").toBool();
  chromaprintDuration = parameter("chromaprintDuration").toReal();
#endif

#if HAVE_GAIA2 
  if (parameter("highlevel").isConfigured()) { 
    svmModels = parameter("highlevel").toVectorString();
  }
#endif

  options.clear();
  setExtractorDefaultOptions();

  if (parameter("profile").isConfigured()) { 
    setExtractorOptions(parameter("profile").toString());

    analysisSampleRate = options.value<Real>("analysisSampleRate");
    startTime = options.value<Real>("startTime");
    endTime = options.value<Real>("endTime");
    requireMbid = options.value<Real>("requireMbid");
  }

  if (options.value<Real>("highlevel.compute")) {
#if HAVE_GAIA2 
    svmModels = options.value<vector<string> >("highlevel.svm_models");
    _svms = AlgorithmFactory::create("MusicExtractorSVM", "svms", svmModels);
#else
    E_WARNING("MusicExtractor: Gaia library is missing. Skipping configuration of SVM models.");
#endif
  }

#if HAVE_LIBCHROMAPRINT
    chromaprintCompute = options.value<Real>("chromaprint.compute");
    chromaprintDuration = options.value<Real>("chromaprint.duration");
#endif
}


void MusicExtractor::setExtractorDefaultOptions() {
  // general
  options.set("startTime", startTime);
  options.set("endTime", endTime);
  options.set("analysisSampleRate", analysisSampleRate);
  options.set("requireMbid", requireMbid);

  // lowlevel
  options.set("lowlevel.frameSize", lowlevelFrameSize);
  options.set("lowlevel.hopSize", lowlevelHopSize);
  options.set("lowlevel.zeroPadding", lowlevelZeroPadding);
  options.set("lowlevel.windowType", lowlevelWindowType);
  options.set("lowlevel.silentFrames", lowlevelSilentFrames);

  // tonal
  options.set("tonal.frameSize", tonalFrameSize);
  options.set("tonal.hopSize", tonalHopSize);
  options.set("tonal.zeroPadding", tonalZeroPadding);
  options.set("tonal.windowType", tonalWindowType);
  options.set("tonal.silentFrames", tonalSilentFrames);

  // average_loudness
  options.set("average_loudness.frameSize", loudnessFrameSize);
  options.set("average_loudness.hopSize", loudnessHopSize);
  //options.set("average_loudness.windowType", loudnessWindowType);
  //options.set("average_loudness.silentFrames", loudnessSilentFrames);

  // rhythm
  options.set("rhythm.method", rhythmMethod);
  options.set("rhythm.minTempo", rhythmMinTempo);
  options.set("rhythm.maxTempo", rhythmMaxTempo);

  // x9: which TempoCNN model rhythm.bpm_tempocnn comes from, of those this
  // build carries. A profile may name another; the algorithm says what it has
  // if it is asked for one that is not there.
  options.set("x9.model", string("deeptemp"));

  // statistics
  options.set("lowlevel.stats", lowlevelStats); 
  options.set("tonal.stats", tonalStats);
  options.set("rhythm.stats", rhythmStats);

  options.set("lowlevel.mfccStats", mfccStats);
  options.set("lowlevel.gfccStats", gfccStats);

  // high-level
  options.set("highlevel.compute", false);
#if HAVE_GAIA2
  if (!svmModels.empty()) {
    options.add("highlevel.svm_models", svmModels);
    options.set("highlevel.compute", true);
  }
#endif

#if HAVE_LIBCHROMAPRINT
    options.set("chromaprint.compute", chromaprintCompute);
    options.set("chromaprint.duration", chromaprintDuration);
#endif
  
}


void MusicExtractor::compute() {
  const string& audioFilename = _audiofile.get();

  // x6 (drop 3): compute straight into the output pools. The extractor used to
  // fill a local `results` and `stats` and copy both into the outputs at the
  // end of compute(), so the whole frame-level pool was held twice at the
  // run's peak; the copies were the only readers of the locals.
  Pool& results = _resultsFrames.get();
  Pool& stats = _resultsStats.get();
  results.clear();
  stats.clear();

  // x7 shared decode: phase 2 records the decoded stream into an in-memory
  // spool (audioloader_spool.h) and phases 3-5 replay it instead of decoding
  // the file three more times. Off with x7.sharedDecode: 0; capped per track by
  // x7.spoolMaxBytes (default 256 MiB) - a larger track is decoded by every pass
  // as before. The guard frees the spool on every exit from here.
  _spoolKey.clear();
  _replayMode = "none";
  if (x6on(options, "x7.sharedDecode")) {
    double cap = options.contains<Real>("x7.spoolMaxBytes") ? options.value<Real>("x7.spoolMaxBytes") : 268435456.0;
    if (cap >= 1) {
      ostringstream key;
      key << "x7spool:" << (const void*)this;
      _spoolKey = key.str();
      audioloader_spool::create(_spoolKey, (uint64_t)cap);
    }
  }
  audioloader_spool::Guard spoolGuard(_spoolKey);

  streaming::AlgorithmFactory& factory = streaming::AlgorithmFactory::instance();

  results.set("metadata.version.essentia", essentia::version);
  results.set("metadata.version.essentia_git_sha", essentia::version_git_sha);
  results.set("metadata.version.extractor", MUSIC_EXTRACTOR_VERSION);
  // TODO: extractor_build_id

  results.set("metadata.audio_properties.analysis.equal_loudness", false);
  results.set("metadata.audio_properties.analysis.sample_rate", analysisSampleRate);
  results.set("metadata.audio_properties.analysis.downmix", downmix);
  results.set("metadata.audio_properties.analysis.start_time", startTime);
  //results.set("metadata.audio_properties.analysis.end_time", endTime);

  // TODO: we still compute some low-level descriptors with equal loudness filter...
  // TODO: remove for consistency? evaluate on classification tasks?
  
  // x6profile phases (timed only under ESSENTIA_PROFILE): each phase's "total"
  // step minus its algorithms' process() time is setup and pool overhead
  E_INFO("MusicExtractor: Read metadata");
  x6profile::setPhase("1 metadata");
  { x6profile::Scope total("total"); readMetadata(audioFilename, results); }

  if (requireMbid
      && !results.contains<vector<string> >("metadata.tags.musicbrainz_trackid")
      && !results.contains<string>("metadata.tags.musicbrainz_trackid")) {
      throw EssentiaException("MusicExtractor: Error processing ", audioFilename, " file: cannot find musicbrainz recording id");
  }
  
  E_INFO("MusicExtractor: Compute md5 audio hash, codec, length, and EBU 128 loudness");
  x6profile::setPhase("2 audio_metadata");
  { x6profile::Scope total("total"); computeAudioMetadata(audioFilename, results); }

  if (!_spoolKey.empty()) {
    audioloader_spool::Spool* s = audioloader_spool::find(_spoolKey);
    if (s && s->complete()) {
      _replayMode = "replay";
      E_INFO("MusicExtractor: shared decode: " << s->records() << " frames, " << s->payload() << " bytes held in RAM");
    }
    else {
      E_INFO("MusicExtractor: shared decode off for this track (over the spool cap); every pass decodes it");
    }
  }

  E_INFO("MusicExtractor: Replay gain");
  x6profile::setPhase("3 replay_gain");
  { x6profile::Scope total("total"); computeReplayGain(audioFilename, results); }

  #if HAVE_LIBCHROMAPRINT
    if (chromaprintCompute) {
      E_INFO("MusicExtractor: Chromaprint");
      computeChromaPrint(audioFilename, results);
    }
  #else
    E_WARNING("MusicExtractor: Chromaprint library is missing. Skipping computation of the Chromaprint.");
  #endif
    
  E_INFO("MusicExtractor: Compute audio features");

  // normalize the audio with replay gain and compute as many lowlevel, rhythm,
  // and tonal descriptors as possible

  x6profile::setPhase("4 network1");
  double x6t0 = x6profile::enabled() ? x6profile::now() : 0;
  streaming::Algorithm* loader = factory.create("EasyLoader",
                                    "filename",   audioFilename,
                                    "sampleRate", analysisSampleRate,
                                    "startTime",  startTime,
                                    "endTime",    endTime,
                                    "replayGain", replayGain,
                                    "downmix",    downmix,
                                    "spoolKey",   _spoolKey,     // x7: replay phase 2's decode
                                    "spoolMode",  _replayMode);
  MusicLowlevelDescriptors *lowlevel = new MusicLowlevelDescriptors(options);
  MusicRhythmDescriptors *rhythm = new MusicRhythmDescriptors(options);
  MusicTonalDescriptors *tonal = new MusicTonalDescriptors(options);
  
  SourceBase& source = loader->output("audio");
  lowlevel->createNetworkNeqLoud(source, results);
  lowlevel->createNetworkEqLoud(source, results);
  lowlevel->createNetworkLoudness(source, results);
  rhythm->createNetwork(source, results);
  tonal->createNetworkTuningFrequency(source, results);

  scheduler::Network network(loader);
  network.run();

  // Descriptors that require values from other descriptors in the previous chain
  { x6profile::Scope step("computeAverageLoudness"); lowlevel->computeAverageLoudness(results); }  // requires 'loudness'
  if (x6profile::enabled()) x6profile::addStep("total", x6profile::now() - x6t0);   // encloses the step above

  x6profile::setPhase("5 network2");
  x6t0 = x6profile::enabled() ? x6profile::now() : 0;
  streaming::Algorithm* loader_2 = factory.create("EasyLoader",
                                       "filename",   audioFilename,
                                       "sampleRate", analysisSampleRate,
                                       "startTime",  startTime,
                                       "endTime",    endTime,
                                       "replayGain", replayGain,
                                       "downmix",    downmix,
                                       "spoolKey",   _spoolKey,     // x7: replay phase 2's decode
                                       "spoolMode",  _replayMode);

  SourceBase& source_2 = loader_2->output("audio");
  rhythm->createNetworkBeatsLoudness(source_2, results);  // requires 'beat_positions'
  tonal->createNetwork(source_2, results);                // requires 'tuning frequency'

  scheduler::Network network_2(loader_2);
  network_2.run();
  // network2's own time so far. The TempoCNN branch below is its own phase on its
  // own clock; network2's total is closed after the branch from this plus what
  // follows it, so neither phase carries the other's time (before this, the
  // branch's setPhase ran ahead of network2's addStep and reset x6t0: network2
  // read 0 and the branch's total carried network2's tail - found 2026-12-08)
  double x6network2 = x6profile::enabled() ? x6profile::now() - x6t0 : 0;

  // x9: TempoCNN's tempo, beside rhythm.bpm. Off with x9.tempocnn: 0.
  //
  // Its own loader, not the analysis signal: the model wants mono at 11025 Hz,
  // and the one resample from the file's rate is exactly what Essentia's
  // recommended MonoLoader(sampleRate=11025, resampleQuality=4) >> TempoCNN
  // pipeline does - which is what this is gated against. The analysis signal
  // would be the wrong audio twice over: it is at 44100, and EasyLoader has
  // replay-gained and CLIPPED it (Scale clips at 1.0 by default). A plain gain
  // would not matter, because the per-patch standardization divides it out, but
  // clipping is not a gain.
  //
  // No second decode: this reads the same x7 spool the other passes replay, so
  // it must run before the release below.
  if (x6on(options, "x9.tempocnn")) {
    x6profile::setPhase("5b tempocnn");
    double x9t0 = x6profile::enabled() ? x6profile::now() : 0;
    streaming::Algorithm* loader_t = factory.create("MonoLoader",
                                         "filename",        audioFilename,
                                         "sampleRate",      (Real)essentia::tempocnn::kSampleRate,
                                         "resampleQuality", 4,
                                         "downmix",         downmix,
                                         "spoolKey",        _spoolKey,
                                         "spoolMode",       _replayMode);
    // The requested slice, which MonoLoader has no parameters for: both
    // EasyLoader passes above honour startTime/endTime, so without this the
    // tempo would describe the whole file while every other feature described
    // the slice (found in review, 2026-12-08). A Trimmer rather than
    // EasyLoader, because EasyLoader would also replay-gain and clip the audio,
    // which is the thing this branch has its own loader to avoid.
    streaming::Algorithm* trim_t = factory.create("Trimmer",
                                       "sampleRate", (Real)essentia::tempocnn::kSampleRate,
                                       "startTime",  startTime,
                                       "endTime",    endTime);
    loader_t->output("audio") >> trim_t->input("signal");
    rhythm->createNetworkTempoCNN(trim_t->output("signal"), results);
    scheduler::Network network_t(loader_t);
    network_t.run();
    if (x6profile::enabled()) x6profile::addStep("total", x6profile::now() - x9t0);
    x6profile::setPhase("5 network2");   // what follows is network2's again
  }
  x6t0 = x6profile::enabled() ? x6profile::now() : 0;

  // x7: the last replay is done - free the spool before aggregation and output
  if (!_spoolKey.empty()) audioloader_spool::release(_spoolKey);

  // Descriptors that require values from other descriptors in the previous chain
  { x6profile::Scope step("computeTuningSystemFeatures"); tonal->computeTuningSystemFeatures(results); } // requires 'hpcp_highres'
  if (x6profile::enabled()) x6profile::addStep("total", x6network2 + x6profile::now() - x6t0);   // network2's run, the spool release and the step above

  // TODO is this necessary? tuning_frequency should always have one value:
  Real tuningFreq = results.value<vector<Real> >(tonal->nameSpace + "tuning_frequency").back();
  results.remove(tonal->nameSpace + "tuning_frequency");
  results.set(tonal->nameSpace + "tuning_frequency", tuningFreq);
  

  E_INFO("MusicExtractor: Compute aggregation");
  x6profile::setPhase("6 aggregation");
  { x6profile::Scope total("total"); computeAggregation(results, stats); }

  // pre-trained classifiers are only available in branches devoted for that
  // (eg: 2.0.1)
  if (options.value<Real>("highlevel.compute")) {
#if HAVE_GAIA2    
    E_INFO("MusicExtractor: SVM models");
    _svms->input("pool").set(stats);
    _svms->output("pool").set(stats);
    _svms->compute();
#else
    E_WARNING("MusicExtractor: Gaia library is missing. Skipping computation of SVM models.");
#endif
  }
  E_INFO("All done");
}


namespace {

// One descriptor's frames, those `keep` marks, aggregated and put in place of
// the statistics taken over every frame. One descriptor at a time, so a long
// track's frames are never held twice.
template <typename T>
void reaggregate(const string& name, const vector<T>& frames, const vector<char>& keep,
                 standard::Algorithm* aggregator, Pool& poolStats) {
  Pool kept, stats;
  for (size_t i = 0; i < frames.size(); i++) if (keep[i]) kept.add(name, frames[i]);
  aggregator->input("input").set(kept);
  aggregator->output("output").set(stats);
  aggregator->compute();
  poolStats.merge(stats, "replace");
}

// Marks the frames worth keeping; true when some are dropped and some are left.
bool someOfEach(const vector<char>& keep) {
  size_t n = 0;
  for (size_t i = 0; i < keep.size(); i++) if (keep[i]) n++;
  return n > 0 && n < keep.size();
}

// Averages over the sound, not over the silence (output-x64.10, 2026-12-11).
// The frame cutter puts random noise in a frame with no sound, so that frame's
// spectrum is the noise's: a 1 kHz tone with as much silence around it read a
// 6 kHz centroid, and 80% of a sample of real tracks have such frames at their
// ends. A frame is left out when its spectral energy is under 1e-9, which every
// noise-filled frame is and which is about -95 dB after the gain stage. The
// silence rates count those frames and stay over all of them. The momentary and
// short-term loudness averages leave out windows at or under -70 LUFS, the
// absolute gate the integrated loudness has (a silent window is -300).
// The per-frame series in the frames output are untouched. A track with nothing
// else keeps its statistics over every frame.
void aggregateWithoutSilence(Pool& pool, Pool& poolStats, standard::Algorithm* aggregator) {
  const map<string, vector<Real> >& scalars = pool.getRealPool();
  const map<string, vector<vector<Real> > >& vectors = pool.getVectorRealPool();

  map<string, vector<Real> >::const_iterator energy = scalars.find("lowlevel.spectral_energy");
  if (energy != scalars.end()) {
    vector<char> keep(energy->second.size());
    for (size_t i = 0; i < keep.size(); i++) keep[i] = energy->second[i] >= (Real)1e-9 ? 1 : 0;
    if (someOfEach(keep)) {
      for (map<string, vector<Real> >::const_iterator it = scalars.begin(); it != scalars.end(); ++it) {
        if (it->first.compare(0, 9, "lowlevel.") != 0 || it->second.size() != keep.size()) continue;
        if (it->first.compare(0, 21, "lowlevel.silence_rate") == 0 || it->first.compare(0, 22, "lowlevel.loudness_ebu1") == 0) continue;
        reaggregate(it->first, it->second, keep, aggregator, poolStats);
      }
      for (map<string, vector<vector<Real> > >::const_iterator it = vectors.begin(); it != vectors.end(); ++it) {
        if (it->first.compare(0, 9, "lowlevel.") != 0 || it->second.size() != keep.size()) continue;
        reaggregate(it->first, it->second, keep, aggregator, poolStats);
      }
    }
  }

  const char* levels[] = { "lowlevel.loudness_ebu128.momentary", "lowlevel.loudness_ebu128.short_term" };
  for (int l = 0; l < 2; l++) {
    map<string, vector<Real> >::const_iterator it = scalars.find(levels[l]);
    if (it == scalars.end()) continue;
    vector<char> keep(it->second.size());
    for (size_t i = 0; i < keep.size(); i++) keep[i] = it->second[i] > (Real)-70.0 ? 1 : 0;
    if (someOfEach(keep)) reaggregate(it->first, it->second, keep, aggregator, poolStats);
  }
}

} // namespace


void MusicExtractor::computeAggregation(Pool& pool, Pool& poolStats){

  // choose which descriptors stats to output
  const char* defaultStats[] = { "mean", "var", "stdev", "median", "min", "max", "dmean", "dmean2", "dvar", "dvar2" };

  map<string, vector<string> > exceptions;
  const vector<string>& descNames = pool.descriptorNames();
  for (int i=0; i<(int)descNames.size(); i++) {
    if (descNames[i].find("lowlevel.mfcc") != string::npos) {
      exceptions[descNames[i]] = options.value<vector<string> >("lowlevel.mfccStats");
      continue;
    }
    if (descNames[i].find("lowlevel.gfcc") != string::npos) {
      exceptions[descNames[i]] = options.value<vector<string> >("lowlevel.gfccStats");
      continue;
    }
    if (descNames[i].find("lowlevel.") != string::npos) {
      exceptions[descNames[i]] = options.value<vector<string> >("lowlevel.stats");
      continue;
    }
    if (descNames[i].find("rhythm.") != string::npos) {
      exceptions[descNames[i]] = options.value<vector<string> >("rhythm.stats");
      continue;
    }
    if (descNames[i].find("tonal.") != string::npos) {
      exceptions[descNames[i]] = options.value<vector<string> >("tonal.stats");
      continue;
    }
  }

  standard::Algorithm* aggregator = standard::AlgorithmFactory::create("PoolAggregator",
                                                                       "defaultStats", arrayToVector<string>(defaultStats),
                                                                       "exceptions", exceptions);
  aggregator->input("input").set(pool);
  aggregator->output("output").set(poolStats);

  aggregator->compute();

  aggregateWithoutSilence(pool, poolStats, aggregator);

  // add descriptors that may be missing due to content
  const Real emptyVector[] = { 0, 0, 0, 0, 0, 0};

  int statsSize = int(sizeof(defaultStats)/sizeof(defaultStats[0]));

  if (!pool.contains<vector<Real> >("rhythm.beats_loudness")) {
    for (int i=0; i<statsSize; i++)
        poolStats.set(string("rhythm.beats_loudness.")+defaultStats[i], 0);
  }

  if (!pool.contains<vector<vector<Real> > >("rhythm.beats_loudness_band_ratio")) {
    for (int i=0; i<statsSize; i++)
      poolStats.set(string("rhythm.beats_loudness_band_ratio.")+defaultStats[i], arrayToVector<Real>(emptyVector));
  }

  // Code below was a workaround for the cases when beats_loudness_band_ratio contains a single vector.
  // Now, PoolAggregator computes the statistics is this case too.
  /*
  else if (pool.value<vector<vector<Real> > >("rhythm.beats_loudness_band_ratio").size() < 2) {
    poolStats.remove(string("rhythm.beats_loudness_band_ratio"));
    for (int i=0; i<statsSize; i++) {
      if(i==1 || i==6 || i==7)// var, dvar and dvar2 are 0
        poolStats.set(string("rhythm.beats_loudness_band_ratio.")+defaultStats[i], arrayToVector<Real>(emptyVector));
      else
        poolStats.set(string("rhythm.beats_loudness_band_ratio.")+defaultStats[i], pool.value<vector<vector<Real> > >("rhythm.beats_loudness_band_ratio")[0]);
    }
  }
  */


  // variable descriptor length counts:

  // poolStats.set(string("rhythm.onset_count"), pool.value<vector<Real> >("rhythm.onset_times").size());
  poolStats.set(string("rhythm.beats_count"), pool.value<vector<Real> >("rhythm.beats_position").size());
  //poolStats.set(string("tonal.chords_count"), pool.value<vector<string> >("tonal.chords_progression").size());

  delete aggregator;
}


void MusicExtractor::readMetadata(const string& audioFilename, Pool& results) {
  // Pool Connector in streaming mode currently does not support Pool sources,
  // therefore, using standard mode

  // TODO this should not be hardcoded here, this could be a part of (default) profile file configuration,
  // or passed as a parameter.
  vector<string> whitelist = arrayToVector<string>(tagWhitelist);
  standard::Algorithm* metadata = standard::AlgorithmFactory::create("MetadataReader",
                                                                     "filename", audioFilename,
                                                                     "failOnError", true,
                                                                     "tagPoolName", "metadata.tags",
                                                                     "filterMetadata", true,
                                                                     "filterMetadataTags", whitelist);
  string title, artist, album, comment, genre, tracknumber, date;
  int duration, sampleRate, bitrate, channels;

  Pool poolTags;
  metadata->output("title").set(title);
  metadata->output("artist").set(artist);
  metadata->output("album").set(album);
  metadata->output("comment").set(comment);
  metadata->output("genre").set(genre);
  metadata->output("tracknumber").set(tracknumber);
  metadata->output("date").set(date);

  metadata->output("bitrate").set(bitrate);
  metadata->output("channels").set(channels);
  metadata->output("duration").set(duration);
  metadata->output("sampleRate").set(sampleRate);

  metadata->output("tagPool").set(poolTags);

  metadata->compute();

  results.merge(poolTags);
  delete metadata;

#if defined(OS_WIN32) && !defined(OS_MINGW)
  string slash = "\\";
#else
  string slash = "/";
#endif

  string basename;
  size_t found = audioFilename.rfind(slash);
  if (found != string::npos) {
    basename = audioFilename.substr(found+1);
  } else {
    basename = audioFilename;
  }
  results.set("metadata.tags.file_name", basename);

  /*
  AlgorithmFactory& factory = AlgorithmFactory::instance();
  Algorithm* metadata = factory.create("MetadataReader",
                                       "filename", audioFilename,
                                       "failOnError", true);

  metadata->output("title")       >> PC(results, "metadata.tags.title");
  metadata->output("artist")      >> PC(results, "metadata.tags.artist");
  metadata->output("album")       >> PC(results, "metadata.tags.album");
  metadata->output("comment")     >> PC(results, "metadata.tags.comment");
  metadata->output("genre")       >> PC(results, "metadata.tags.genre");
  metadata->output("tracknumber") >> PC(results, "metadata.tags.tracknumber");
  metadata->output("date")        >> PC(results, "metadata.tags.date");
  //metadata->output("tagPool")     >> PC(results, "metadata.tags.all");  // currently not supported
  metadata->output("bitrate")     >> PC(results, "metadata.audio_properties.bitrate");
  metadata->output("channels")    >> PC(results, "metadata.audio_properties.channels");
  // let audio loader take care of duration and samplerate because libtag can be wrong
  metadata->output("duration")    >> NOWHERE;
  metadata->output("sampleRate")  >> NOWHERE;
  Network(metadata).run();
  */
}


void MusicExtractor::computeAudioMetadata(const string& audioFilename, Pool& results) {
  streaming::AlgorithmFactory& factory = streaming::AlgorithmFactory::instance();
  // x6 (drop 2): x6.md5 off = no MD5 over the encoded packets and no
  // md5_encoded key (x6options.h; absent = on)
  const bool md5 = x6on(options, "x6.md5");
  // x7: this loader also records the decoded stream for passes 3-5 (no key = off)
  streaming::Algorithm* loader = factory.create("AudioLoader",
                                                "filename",   audioFilename,
                                                "computeMD5", md5,
                                                "spoolKey",   _spoolKey,
                                                "spoolMode",  "record");

  if (md5) loader->output("md5")    >> PC(results, "metadata.audio_properties.md5_encoded");
  else     loader->output("md5")    >> NOWHERE;
  loader->output("sampleRate")      >> PC(results, "metadata.audio_properties.sample_rate");
  loader->output("numberChannels")  >> PC(results, "metadata.audio_properties.number_channels");
  loader->output("bit_rate")        >> PC(results, "metadata.audio_properties.bit_rate");
  loader->output("codec")           >> PC(results, "metadata.audio_properties.codec");

  streaming::Algorithm* demuxer = factory.create("StereoDemuxer");
  streaming::Algorithm* muxer = factory.create("StereoMuxer");
  streaming::Algorithm* resampleR = factory.create("Resample");
  streaming::Algorithm* resampleL = factory.create("Resample");
  streaming::Algorithm* trimmer = factory.create("StereoTrimmer");
  streaming::Algorithm* loudness = factory.create("LoudnessEBUR128");

  Real inputSampleRate = lastTokenProduced<Real>(loader->output("sampleRate"));
  resampleR->configure("inputSampleRate", inputSampleRate,
                       "outputSampleRate", analysisSampleRate);
  resampleL->configure("inputSampleRate", inputSampleRate,
                       "outputSampleRate", analysisSampleRate);
  trimmer->configure("sampleRate", analysisSampleRate,
                     "startTime", startTime,
                     "endTime", endTime);

  // TODO implement StereoLoader algorithm instead of hardcoding this chain
  loader->output("audio")      >> demuxer->input("audio");
  demuxer->output("left")      >> resampleL->input("signal");
  demuxer->output("right")     >> resampleR->input("signal");
  resampleR->output("signal")  >> muxer->input("right");
  resampleL->output("signal")  >> muxer->input("left");
  muxer->output("audio")       >> trimmer->input("signal");
  trimmer->output("signal")    >> loudness->input("signal");
  loudness->output("integratedLoudness") >> PC(results, "lowlevel.loudness_ebu128.integrated");
  loudness->output("momentaryLoudness") >> PC(results, "lowlevel.loudness_ebu128.momentary");
  loudness->output("shortTermLoudness") >> PC(results, "lowlevel.loudness_ebu128.short_term");
  loudness->output("loudnessRange") >> PC(results, "lowlevel.loudness_ebu128.loudness_range");

  scheduler::Network network(loader);
  network.run();
  
  // set length (actually duration) of the file and length of analyzed segment
  Real length = loader->output("audio").totalProduced() / inputSampleRate;
  Real analysis_length = trimmer->output("signal").totalProduced() / analysisSampleRate;

  if (!analysis_length) {
    ostringstream msg;
    msg << "MusicExtractor: empty input signal (analysis startTime: " << startTime
        << ", endTime: " <<  endTime << ", input audio length: " << length << ")";
    throw EssentiaException(msg);
  }

  results.set("metadata.audio_properties.length", length);
  results.set("metadata.audio_properties.analysis.length", analysis_length);

  // This is just our best guess as to if a file is in a lossless or lossy format
  // It won't protect us against people converting from (e.g.) mp3 -> flac
  // before submitting
  const char* losslessCodecs[] = {"alac", "ape", "flac", "shorten", "tak", "truehd", "tta", "wmalossless"};
  vector<string> lossless = arrayToVector<string>(losslessCodecs);
  const string codec = results.value<string>("metadata.audio_properties.codec");
  bool isLossless = find(lossless.begin(), lossless.end(), codec) != lossless.end();
  if (!isLossless && codec.substr(0, 4) == "pcm_") {
      isLossless = true;
  }
  results.set("metadata.audio_properties.lossless", isLossless);
}


void MusicExtractor::computeReplayGain(const string& audioFilename, Pool& results) {

  streaming::AlgorithmFactory& factory = streaming::AlgorithmFactory::instance();

  replayGain = 0.0;
  //int length = 0;

  while (true) {
    streaming::Algorithm* audio = factory.create("EqloudLoader",
                                      "filename",   audioFilename,
                                      "sampleRate", analysisSampleRate,
                                      "startTime",  startTime,
                                      "endTime",    endTime,
                                      "downmix",    downmix,
                                      "spoolKey",   _spoolKey,     // x7: replay phase 2's decode
                                      "spoolMode",  _replayMode);
    streaming::Algorithm* rgain = factory.create("ReplayGain", "applyEqloud", false);

    audio->output("audio")      >> rgain->input("signal");
    rgain->output("replayGain") >> PC(results, "metadata.audio_properties.replay_gain");

    try {
      scheduler::Network network(audio);
      network.run();
      //length = audio->output("audio").totalProduced();
      replayGain = results.value<Real>("metadata.audio_properties.replay_gain");
    }

    catch (const EssentiaException&) {
      if (downmix == "mix") {
        downmix = "left";
      }
      else {
        throw EssentiaException("File looks like a completely silent file");
        //exit(4);
      }

      try {
        results.remove("metadata.audio_properties.replay_gain");
      }
      catch (EssentiaException&) {}
      continue;
    }

    if (replayGain <= 40.0) {
      // normal replay gain value; threshold set to 20 was found too conservative
      break;
    }

    // otherwise, a very high value for replayGain: we are probably analyzing a
    // silence even though it is not a pure digital silence. except if it was
    // some electro music where someone thought it was smart to have opposite
    // left and right channels... Try with only the left channel, then.
    if (downmix == "mix") {
      downmix = "left";
      results.remove("metadata.audio_properties.replay_gain");
    }
    else {
      throw EssentiaException("File looks like a completely silent file... Aborting...");
      //exit(5);
    }
  }
}


void MusicExtractor::setExtractorOptions(const std::string& filename) {

  if (filename.empty()) return;

  Pool opts;
  standard::Algorithm * yaml = standard::AlgorithmFactory::create("YamlInput", "filename", filename);
  yaml->output("pool").set(opts);
  yaml->compute();
  delete yaml;

  // x6 (drop 2): YamlInput ADDS a list's elements (the multi-value string pool)
  // while the defaults above were SET as one vector (the single-vector pool),
  // and Pool::merge refuses a type change - so a profile could never override
  // a statistics list ("...already exists but contains a different data type").
  // Drop the default first; Pool::value<vector<string>>() reads either pool.
  const vector<string> names = opts.descriptorNames();
  for (int i=0; i<(int)names.size(); ++i) options.remove(names[i]);
  options.merge(opts, "replace");
}

#if HAVE_LIBCHROMAPRINT
void MusicExtractor::computeChromaPrint(const string& audioFilename, Pool& results) {
  AlgorithmFactory& factory = standard::AlgorithmFactory::instance();

  Algorithm* audio = factory.create("MonoLoader",
                                    "filename", audioFilename,
                                    "sampleRate", analysisSampleRate,
                                    "downmix", downmix);
  Algorithm* chromaprinter = factory.create("Chromaprinter",
                                            "sampleRate", analysisSampleRate,
                                            "maxLength", chromaprintDuration);

  vector<Real> siganl;
  string chromaprint;

  audio->output("audio").set(siganl);
  chromaprinter->input("signal").set(siganl);

  chromaprinter->output("fingerprint").set(chromaprint);

  try {
    audio->compute();
    chromaprinter->compute();

    results.add("chromaprint.string", chromaprint);
    if (chromaprintDuration == 0.f)
      results.set("chromaprint.duration", results.value<Real>("metadata.audio_properties.length"));
    else
    results.set("chromaprint.duration", chromaprintDuration);
  }
  catch (const EssentiaException& e) {
    throw EssentiaException("MusicExtractor: exception thrown while computing the Chromaprint. ", e.what());
  }
}
#endif

} // namespace standard
} // namespace essentia
