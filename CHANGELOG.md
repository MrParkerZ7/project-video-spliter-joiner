# Changelog

All notable changes to VideoSplitJoiner are documented here. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project aims to follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). The `1.0.0` release is the target
goal; `0.1.0` is the first end-to-end, shippable cut.

## [Unreleased]

### Added
- **Exact cut now works on HEVC (H.265) video** in `.mp4`, `.mov` and `.mkv` files, 10-bit included: only the short piece up to
  the next keyframe is re-encoded, and the picture after it stays your file's own. It needs free space for the kept part
  twice while it runs. An `.mp4` or `.mov` made this way carries the `hev1` label, which Apple's players (QuickTime, iPhone)
  do not play; a Lossless cut keeps the label of your file. Dolby Vision video and HEVC with transparency or a second view
  are still cut on the nearest keyframe, and the row says so.

### Changed
- **The app now runs on .NET 10**, Microsoft's long-term release, supported to November 2028. The .NET 8 runtime it
  carried before is out of support and gets no more security fixes. Nothing to install: the runtime still ships inside the app.

### Fixed
- **Bulk Cut no longer calls a video *Ready* and then skips it when its picture starts late.** Where the first keyframe
  is more than half a second into the file (sound that starts before the picture, or a recording that starts between two
  keyframes), a row with no intro, or with one that snapped to that keyframe, was counted and then skipped by the run. It
  now reads *no-op* and is left out before Run, as a row with its intro at 0 is.
- **Join's compatibility line no longer shows the answer for an earlier list.** After clips were added, removed or
  reordered in quick succession, a check of the earlier list could finish last and overwrite the newer one, leaving
  the line, and with it the Join button, wrong.
- **Cutting from a hard disk is no longer slowed by the app's own pictures.** While a split or a Bulk Cut batch runs, the
  app stops taking hover pictures, row pictures and the waveform from the disk the video is being read from, and takes them
  when the run ends. A playing preview is paused on Split, where it is. The waveform is now drawn after the cut points are
  known, so those come sooner on large `.ts` and `.mpg` files, and Bulk Cut reads such files on one hard disk one after
  another, which is faster than three at once.
- **A join onto a drive without room is refused at once.** A join of large files could copy for minutes, fail at the end
  and say to fix or remove a clip. The join now asks the output's drive for room before it writes anything and names how
  much it needs and how much is free; one that still runs out of space says so.
- **A join no longer loses subtitles without a word.** An `.mkv` or `.mp4` with subtitles (VobSub, SubRip and other kinds),
  joined into a `.ts`, was reported done with no subtitles in it; so were some joins into `.mpg`, `.vob` and `.wmv`. Such a
  join is now refused before it starts and names the kind of file that keeps them.
- **A video whose sound, picture or chapters its file name's ending does not usually hold can be cut.** Splitting an
  `.m4v` with E-AC-3, MP3 or Opus sound or an HEVC picture, a `.3gp` or `.f4v` with AC-3 sound, an `.mp4` with TrueHD, or an
  `.m4v` or `.mov` with chapters stopped with *Could not write header*. The parts of a split, a Bulk Cut and an exact cut now
  keep every track under the same name. A video no MP4 can hold (a Matroska file renamed `.mp4`) is refused as it is loaded,
  before Run, and the message names the track.
- **A split of a `.ts`, `.mpg` or `.vob` no longer moves sound that pauses where the clock breaks, and says what it cannot
  keep.** Where a recording's sound started late or stopped early beside a point where the clock starts again or jumps by
  over an hour, what followed came out 14 to 16 seconds early; it now stays in place. Where it cannot be kept (a sound
  that pauses for over an hour, or a late second sound track in some `.ts` files), the result now names the parts whose
  sound may be out of step. A file with no sound keeps a jump of its clock as one still picture, as before, and the split
  now says so. Where two recordings in a file share a time and the first has no cut point at a cut, a split into all parts
  now says that the cut moved, or stops before writing a part that would hold nothing of its range; a part that ends late
  says so too. A part whose sound stops before the part does no longer takes sound from later in the file into its end, and
  a part of such a file with B-pictures is no longer said to be cut late when it is not. A file with a broken clock takes a
  little longer to split, since it is read once more.
- **A split of a `.ts`, `.mpg` or `.vob` no longer reports done with the sound out of step or a part from the wrong place,
  where the picture shows no break.** Where the sound paused for over 10 seconds while the picture ran on, or a second sound
  track paused or came back late, everything after came out 15 to 20 seconds early; it now stays in place. A part cut at a
  time that two recordings of the file share is now written from the first of them; where that cannot be done safely the
  part is refused before anything is written, and the message says how to cut it. A `.mpg` or `.vob` with no sound keeps its
  long still pictures, and one whose clock jumps no longer writes a picture minutes out of place. A damaged picture or sound
  time, which could leave a few seconds of still picture and move the later cuts early, is now said in the result. A split of
  such a file with sound takes a little longer, since the sound is read once more.
- **A split of a `.ts`, `.mpg` or `.vob` with a broken clock no longer reports done over damaged parts.** Where the sound
  stopped for only part of a long still picture, or came back well after the picture when the clock jumped, the parts came
  out with picture and sound up to about 14 seconds apart; they now stay together. A part that would run across a point
  where the clock starts again or jumps ahead, and end at a cut after it, is refused before anything is written and says
  what to do (split at a point before it first, then cut the last part); until now such a cut failed with an ffmpeg segment
  error or landed somewhere else. Where a clock goes back by 10 seconds or less, or a split keeps a jump, the part that
  holds the place can show one picture with no sound there, and the result now says so.
- **A join no longer freezes a stretch of a `.ts`, `.mpg` or `.vob` and reports done.** A `.ts` whose clock goes back partway
  through (stream segments put end to end) was joined with about half its pictures standing still, and a file whose clock
  jumps ahead, picture and sound together, left one picture on screen for the whole jump. Both are now refused before the
  join starts, with the way that works: split the file on the Split tab with a cut before that point and join the two parts.
  Where a split would not mend it (a `.ts` that goes back by 10 seconds or less, or a jump in a `.ts` that also holds a
  long still), the message says to join the separate files it was made from. A split of a `.ts` whose sound runs a little
  past a jump now mends it. A picture that stands still while the sound runs on joins as before, for over an hour too
  (such a `.mpg` or `.vob` was refused).
- **A join no longer writes `.mpg` or `.vob` pictures at wrong times and reports done.** Where a file's clock goes back
  partway through (a second recording whose clock starts over, as a disc can hold), the joined video froze for a stretch.
  Such a join is now refused before it starts: split the file in two on the Split tab and join the two parts. An `.mpg` with an H.264 or
  HEVC picture states no time for most pictures, so a join into `.mp4` or `.mov` showed some at the wrong times, and into
  `.mkv` failed with ffmpeg's error; such a join is now refused too, and `.ts` or `.mpg` named.
- **A join of GoPro videos into `.mkv` is refused before it starts, and names the output that works.** An `.mkv`,
  `.mka`, `.m4v` and a few other kinds of file cannot hold the data track a GoPro records, and the join failed with
  ffmpeg's error. Give the output a name ending in `.mp4` or `.mov`, which keeps the data; a DVD's `.vob` files, which
  carry a track of their own, join into a `.ts` too.
- **A DVD's `.vob` files can be split, cut and joined.** Their navigation data (the disc's menu and chapter points) stopped
  every split and Bulk Cut of a `.vob`, and a join into `.mp4`, `.mov`, `.vob` or `.mpg`, with ffmpeg's error. It is now
  left out, and the result line says so; a `.ts` join still keeps it. A join into `.mkv` or `.m2ts`, refused until now, is
  made too.
- **A join no longer loses a DVD's LPCM sound or subtitles without a word.** Joined into a `.ts`, they were written as data
  no player reads, and the join was reported done. Such a join, and one that failed with ffmpeg's error over them, is now
  refused before it starts and names the kind of file that keeps them.
- **Joined `.mpg` and `.vob` videos with MPEG-1 or MPEG-2 picture keep their timing.** A join of such files into `.mp4` or
  `.mov` could give some pictures the time of another one and report done, and into `.mkv` it failed with ffmpeg's error.
- **A join now says what it left out of a later video.** Where a later video has a subtitle, a second picture, a cover
  picture or a GoPro's data track that the first video has no track for, the joined file was made without it and reported
  done with no word. The result line now says so.
- **A join no longer writes into a GoPro's data what is not its data.** Where a later video has a subtitle or a cover
  picture at the place of the first video's GoPro data track, or counts the time of its own data in other steps, it was
  written into that track: the data was spoiled, or the joined file stated a length many times too long, and the join was
  reported done. (A subtitle in
  other steps was refused instead, naming a way out that does not work for such a video.) The join is now made without the
  first video's data track, and the result line says so.
- **Videos with a second sound the app cannot read, such as an iPhone's Spatial Audio, can be split.** A split or a Bulk
  Cut of such an `.mp4` or `.mkv` failed with ffmpeg's error, and of a `.mov` wrote a sound track that nothing can play.
  The picture and the ordinary sound are now cut, and the result says that a sound track was not copied.
- **Videos with a second sound the app cannot read, such as an iPhone's Spatial Audio, can be joined.** Two such videos
  made the join fail with ffmpeg's error, and one beside a video without that sound could be refused. The picture and the
  ordinary sound are now joined, and the result line says which videos' extra sound was left out. A later video's extra
  sound track with no place in the result was left out with no word; the result line now names that video.
- **A join no longer writes a GoPro's data into another video's subtitle or cover.** The data track that a GoPro records,
  in a later video at the place where the first video keeps a subtitle, broke the subtitles; at a cover picture it broke
  that picture. The join was reported done. A join with a subtitle there is now refused before it starts. A cover picture
  of the first video, or a data track of another kind, is left out instead, and the result line says so.
- **Videos with chapters, or with MP4 subtitles, no longer make a join fail with ffmpeg's error.** A join of videos with
  chapters now works into every format that takes their picture and sound, `.mov` and `.mkv` included. A join has never kept
  chapters, and the result line now says so. An `.mkv` cannot hold an MP4 subtitle without converting it: where the first
  clip has one, the join now stops before it starts and names the output that keeps the subtitle.
- **A cut from a video that was cut off part way now says it came out short.** A partial download, or a recording that
  stopped, can still state its whole length. A split or a Bulk Cut that reached past where the footage stops wrote less
  than was asked and was reported done with no word. It is still written, and now carries a warning: how far the video
  really goes and how much shorter than asked the part is. A lossless cut ends on a keyframe, so it can also lose the last
  seconds before the footage stops. A Bulk Cut row shows the warning; the Split screen's status line counts it.
- **A join now says when uncompressed sound gets out of step with the picture.** Some cameras record uncompressed (PCM)
  sound. Where a clip's sound does not start and end with its picture, as a trimmed clip's often does not, joining into an
  `.mp4`, `.mov` or `.avi` moved all the later sound by the difference, a little more at every joint, and the join was
  reported done with no word. The join is still made, and the result line now says how far the sound is out, which way and
  by which clip. An `.mkv` output keeps each clip's sound with its picture.
- **A join now says when a clip was cut off part way.** A partial download, or a recording that stopped, can still state
  its whole length. The join then held a stretch with no picture or sound where the missing part belonged, and was reported
  done with no word. The join is still made, and the result line now names the clip, how much is missing and where the gap
  is. An Exact cut that ffmpeg could not read to its end now fails, instead of being reported done seconds short.
- **A join no longer writes sound minutes past the picture.** Videos saved in different formats (an `.mkv` and an `.mp4`, say)
  can count their sound in different time steps. Joined, the later clip's sound was written at the wrong times: long after the
  picture ended, or piled onto the first clip's, and the join was reported done. Subtitles went the same way. Such a join is now
  refused before it starts, and says how to go on: save every clip again as `.mkv`, without re-encoding.
- **A join no longer stops partway and says it is done.** An `.mp4` or `.mov` file that starts between keyframes and hides
  its start (the tail of a capture), joined after another clip, stopped the join at that clip: it and every clip after it
  were missing, and the join was reported done. Such a clip is now joined after the one before; where that one states no
  length (a recording never finished), the join is refused and says how to go on. A join that stops reading a clip for
  another reason, such as a partly downloaded `.mp4`, is now refused too, instead of leaving footage out unsaid.
- **A join keeps the start of a first clip that begins between keyframes.** As the first clip (or the only one), an `.mp4`
  or `.mov` that starts between keyframes lost the pictures ahead of its first keyframe, so the joined video's picture began
  later than the clip's own, with nothing said. They are now copied, as a later clip's are. As in the clip itself, many
  players show nothing of them, or broken pictures, until the first keyframe. A `.ts` output cannot hold them: there the
  result line now says they are left out.
- **A join keeps what a trimmed video hides at its end.** Some `.mp4` and `.mov` videos trimmed without re-encoding still hold
  the footage after the cut, marked as hidden. Joined, that footage showed, and ahead of another clip it was squeezed onto the
  joint as broken pictures, with nothing said. The join now ends such a clip where it ends, give or take a few pictures the
  last ones are built from, and a clip trimmed in the ordinary way no longer has its last picture squeezed into the next. A
  video put together from several pieces is left as it is, and the join says so.
- **Parts of a video joined back together show the video you split.** Some `.mp4`, `.mov` and `.mkv` videos (with open groups
  of pictures) keep the picture at a cut in both of its neighbouring parts, so that each plays on its own. Joined back in
  order, an H.264 video then showed broken pictures for some seconds after the cut, with nothing said, and an MPEG-2 or MPEG-4
  video showed one picture twice. The join now writes that picture once.
- **Videos with a timecode track can be split.** Splitting an `.mp4`, `.m4v` or other such file that holds a camera's timecode or
  other metadata track failed before anything was written. It now writes its parts with all picture and sound; the data tracks
  are not copied, and the split finishes with a warning. A `.mov` keeps its timecode, as before (a split into all its parts can leave it
  in part 1 only, and then says so). An iPhone's metadata track in a `.mov` was written so that nothing could read
  it; it is now left out, with a warning.
- **A video put together from several pieces is no longer cut in the wrong place.** Some editors save an `.mp4` or `.mov` as a list of
  pieces of the original footage. Where two pieces meet, a part could hold pictures of another place, or miss all of its own, and the
  split was still reported done, or it failed with no useful reason. A cut that cannot be made there is now refused, and the message names
  the nearest places that work. A part that holds such a place may stutter there: the split then finishes with a warning.
- **A recording that was never finished can be split.** An AVI left behind by a recorder that was stopped or crashed showed no
  length and could not be split, and one written to a pipe showed hours for a few seconds. The app now reads such a file's length
  from its contents: the timeline and the preview work as for any video, and a join puts the next clip right after it. Loading one
  takes longer, since the whole file has to be read to find its length.
- **A `.ts` with long still stretches is split where you cut.** A screen or camera recording saved as `.ts` or `.m2ts`, where the
  picture stands still for over 10 seconds at a time: a part held only a few pictures of the wrong stretch, or two or three
  stretches, and the split still said it was done; other parts, and a split into all of them, failed. Each part now holds its own
  pictures and sound. A split into all parts of such a file takes one run a part.
- **A join keeps what a trimmed first clip hides.** An MP4 or MOV trimmed without re-encoding only hides the footage before
  the trim. Joined alone or as the first clip, all of it came back into the new file. In an MP4 or MOV output it now stays
  hidden, and the result no longer names that clip. A trimmed clip that comes later still shows its footage and is named.
- **A join says when a joint may show broken pictures.** Some videos start with pictures that need footage the file does not
  hold before them: parts of many H.265 files and some H.264 and MPEG ones, as another tool's lossless cut or a split `.ts`
  writes them, and recordings that begin in the middle of a stream. Joined after a different clip they showed broken pictures,
  and the join was reported done with no word about it. The result now names such a clip and says the joint may show some,
  unless the clip ahead of it is the part it was cut after.
- **A video whose cover picture is stored before it is cut on keyframes.** Some `.wmv` and `.mp4` files store their cover art ahead of
  the video. The app took the cover for the video: it found no keyframes, so no cut could snap to one, and a part you picked could
  start or end in the wrong place. Such a file is now cut like any other, and the screens name its video, not its cover.
- **A join no longer writes a broken file because of a cover picture.** Where one clip stores its cover art in the place another has
  sound, a subtitle or video, or the two covers are of different picture formats, the join could put one track into the other and still
  say it was done. Such a pair is now refused with advice, before anything is written.
- **A join no longer writes a broken file when a clip stores its sound ahead of its video.** Joined with a clip that stores its video
  first, each clip's sound went into the other's video track, and the join still said it was done. Such clips, and others whose tracks
  are in another order, are now refused with advice before anything is written. So are clips whose second sound or video track is of
  another format than the first clip's. Where later clips carry extra tracks that cannot be joined beside them, only the first clip's
  tracks are kept, and the result says so.
- **A split warns when it may lose pictures.** Some videos cannot be cut without losing pictures: two video streams, intra refresh, and
  an open-GOP video split into a file that cannot keep the picture at a cut in both parts (`.ts`, `.avi`, `.wmv`, `.mxf` and others).
  Such a split was reported done with no word about it. It now finishes with a warning that some pictures beside a cut may be missing. A
  file with two video streams gets it for any cut.
- **A lossless part keeps its subtitles and every sound track.** On an `.mp4` whose sound starts more than a second late (a `.ts`
  turned into `.mp4`), part 1 showed its first subtitle at the very start. On an `.mkv` with two sound tracks stored apart, a part
  could lose a moment of one of them. Both are fixed.
- **A split into several lossless parts no longer reads the whole video for each one.** A subtitle, cover picture, timecode or font
  in the file made every part read to the end of it. Those tracks are now read once, and each part reads only its own stretch. A
  single part, such as a Bulk Cut row, still reads as before.
- **A lossless part of an `.avi` without an index starts where you cut.** On an `.avi` whose index is missing or cut short (a copy that
  stopped early), every part you picked after the first, and every Bulk Cut row, could begin many seconds early, even at the very start,
  and was still reported done. Such a file is now read from its start to cut the parts you picked, so it takes as long as splitting it
  into all its parts.
- **Videos with a timecode track can be joined.** Joining two camera `.mov` or `.mp4` files that hold a timecode or other metadata
  track failed before anything was written. They now join with all picture and sound; the data tracks are not copied, and the
  result says so. A later clip's timecode or phone metadata track is no longer written into another track of the first clip,
  which broke its subtitles, or made the joined file claim many times its length, with nothing said: where it sits at the
  first clip's cover picture or a camera's data track, that track is left out and the result says so; where it sits at
  picture, sound or subtitles, the join is refused with advice before anything is written.
- **A trimmed `.mp4` or `.mov` no longer brings back what it hides.** The last part of a split could show footage that the file's own
  trim hides after its end, and part 1 could play hidden sound. Both now stay hidden (up to 3 pictures past the end can still show). A
  video that also starts late cannot hide its cut beginning; the result says how much shows.
- **Splitting an open-GOP `.mp4`, `.mov` or `.mkv` into all its parts keeps every picture.** On such a video (many H.265 files, some
  H.264), the last few pictures before a cut could be in no part, and the split was still reported done. The picture at such a cut is
  now in both parts.
- **A lossless part of a `.ts` or `.m2ts` starts where you cut.** On many such files (open-GOP H.264 or H.265), every part after the
  first, and every Bulk Cut row, could begin a few seconds late, or come out with sound only, and was still reported done.
- **A lossless part of an `.avi` or `.flv` starts where you cut.** On most such files with B-frames, every part after the first, and
  every Bulk Cut row, began a few seconds early and was still reported done. Splitting an `.avi` of that kind into all its parts
  failed, and now works. MPEG-2 and MPEG-4 video can be a couple of frames short just before a cut.
- **An Exact cut of a lossless H.264 `.mp4` or `.mov` (what screen recorders write) comes out right.** Everything after the first moments
  was garbled, and the cut was still reported done.
- **An Exact cut of an `.mp4` or `.mov` from a camera or an editor comes out whole.** When the video kept its time on another clock than
  ffmpeg's own (90 kHz, 30000 or QuickTime's 600 are common), everything after the first moments was stretched or squeezed, and the cut was
  still reported done.
- **An Exact cut of an `.mp4` or `.mov` that ends in a quiet stretch stops where you set it.** On a screen recording, a camera clip or
  slides, a cut that kept a middle could end with the first pictures of the next stretch, and was still reported done.
- **A lossless part of an `.mp4`, `.mov` or `.mkv` holds its own pictures and sound.** On a video with stretches of few new pictures (a
  screen recording, a camera, slides), a part could open with seconds of the part before it, and splitting into all the parts could leave
  much of the sound unheard, with no warning. Parts of ordinary files also no longer run a couple of frames past their end. Where the
  video cannot be checked, the result says so. A split into all parts can still hide up to a quarter of a second of sound at a cut.
- **An `.mp4` or `.mov` with H.264 video that keeps one reference picture is offered all its cut points again.** Some encoders
  (x264's fastest settings and Windows' own H.264 encoder among them) leave some out of the file's own index, so a cut could snap
  to one further away, with a warning about a long keyframe gap. Such a file is now read from end to end, as before 1.3.0, so a
  large one takes longer to be ready to cut.

### Added
- **The app notes why an MP4 or MOV had to be read from end to end.** When a video's keyframes cannot be taken from its own
  index, the whole file is read before it is ready to cut. One line about it now goes to
  `%LOCALAPPDATA%\VideoSplitJoiner\logs\keyframe-scan.log`: the time, the file's type and size, the reason and how long the
  read took. It never holds a file or folder name.
- **Bulk Cut: version history for a saved cut profile.** The **✎ Edit…** window has a **History** button that lists what the
  profile's intro and outro were before, newest first, each with **Restore**. One version is kept per edit, the newest 20,
  across restarts; *Save current as…* over a name and a restore from a file keep the old cut too. The name and the picture
  are not kept, and a backup file does not carry the history.

### Changed
- **An MP4 with AV1 or VP9 video is ready to cut without reading the whole file.** Its keyframes are now taken from the
  file's own index, as for H.264 and HEVC, and checked at both ends. A file the app cannot vouch for is read from end to
  end as before.
- **An MKV or WebM is ready to cut without reading the whole file.** Its keyframes are now taken from the file's own index
  (its cue list), checked at both ends, for files written by FFmpeg (OBS records through it) or MKVToolNix. A file written
  by something else, one with no index (a live or unfinished recording) or one the app cannot vouch for is read from end to
  end as before.
- **An Exact cut now works on `.mkv` and `.webm` files.** Every one of them used to be cut on the nearest keyframe instead.
  A file is still cut that way, and its row says why, when its seek index does not match its video, when its video has
  transparency or is lossless or 4:4:4 H.264, when it has two video tracks or no video, or when its name does not match what
  is inside it (an MP4 renamed `.mkv`). The cut keeps the file's title and the chapters of the part you keep. Before it is
  kept, the part after the re-encoded start is compared with the original; if they differ, the lossless cut is made
  instead and the row says so.
- **An Exact cut is never reported done when its re-encoded start cannot be read;** it falls back to the lossless cut and
  says so.
- **An Exact cut now works on more kinds of sound.** A video whose sound is 24-bit or 32-bit PCM (common from cameras),
  big-endian, 8-bit or G.711 PCM, ALAC, DTS, MP2 or IMA ADPCM was turned down with a message about a missing encoder,
  although no sound is encoded; it is now cut exactly. A sound format that cannot be copied safely is named on the row, and
  every sound track is checked, not only the first.
- **An Exact cut of a VP9 video is several times faster.** A cut that took 15 seconds on a 1080p video now takes about 5,
  and a 4K one about 9 seconds instead of nearly a minute, at the same picture quality or better.
- **A large MKV or TS file opens its keyframes much faster the second time, even after a restart.** The app keeps the list it
  read and uses it while the file is unchanged, in `%LOCALAPPDATA%\VideoSplitJoiner\keyframes` (no file names inside, at
  most 32 MB). An update of the app reads each file again once. A very long session also no longer keeps growing what it
  remembers about the files it opened.
- **A profile backup file is readable and a little smaller.** A profile's name is written as you typed it, Thai and other
  letters included, instead of as `\uXXXX` codes, and each picture takes less room. Backups made by earlier versions still
  restore.

### Fixed
- **An Exact cut with an end keeps every picture on a file that stores its sound first.** On some `.mp4`, `.mov` and `.flv` files
  the last half second or so of picture was missing from a cut reported done.
- **Screen readers can read the Split, Join and Bulk Cut screens.** A screen reader, and any tool that drives the app through
  Windows' UI Automation, saw the window's frame and the tab names and nothing inside a tab.
- **The preview picture of a DVD or MPEG video is the one under the pointer.** Hovering the timeline of a `.mpg` or `.vob`
  video showed a frame from further on, up to the next key frame. A picture taken from a raw MPEG video file (`.m2v`,
  `.m1v`) is now the frame at that time too.
- **Use current frame takes the frame you see on a `.ts`, `.mpg` or `.vob` video.** Between two key frames it took the picture
  of the next one. A cut profile's picture taken again when the profile is applied is fixed the same way.
- **The preview works when the app is in a folder with a Thai, emoji or other unusual name.** Where Windows' language
  settings could not write that name, the preview stayed empty although cutting worked.
- **The preview picture at the very start of an FLV, AVI or WMV video is the right one.** On such a video with reordered (B)
  frames, hovering the first second of the timeline showed a frame from two seconds in, a broken picture or nothing, and so
  could a cut-point or profile picture taken in the first 0.13 s.
- **A video you take off the screen is no longer read.** The app lists a video's keyframes in the background, and for a large MKV or
  TS file that reads all of it. After Clear, loading another file or removing a Bulk Cut row it went on to the end of the old
  file and kept it in use. It now stops at once, and Bulk Cut never reads more than three files at a time.
- **A damaged video with an impossible timestamp no longer makes opening it fail with an error.** A file that states a time of
  billions of years now opens, and that one time is ignored.
- **Joining a trimmed video after another clip no longer glitches at the joint.** An MP4 or MOV cut without re-encoding
  keeps the footage before the cut and only hides it. Joined after another clip it was reported done, with a stutter at the
  joint and the sound running late. It now joins cleanly. The footage a later clip hides shows in the joined file, and the
  result now says which clips. A clip with uncompressed (PCM) sound, trimmed more than about a second after a keyframe and placed after
  another, joins cleanly into an `.mkv` file, where the hidden footage before its sound starts plays without sound. Into an MP4 or MOV it cannot, so that join is now refused with what to do
  instead, where before it wrote a file that stuttered with late sound.
- **An Exact cut of an MXF file no longer writes timestamp errors.** On an MXF video without B-frames, a cut that starts
  between keyframes was reported done, but the re-encoded first moment carried its picture times out of order. It is now
  encoded without B-frames, like the rest of such a file.
- **Exact cut no longer reports a broken file as done for a video with two video tracks.** A dual-lens recording cut
  between keyframes gave a file whose second track had timestamp errors. Such a row now takes the lossless cut and says
  why; a cut that only trims the end is still exact.
- **Splitting a trimmed video no longer brings back what you trimmed off.** An MP4 or MOV cut without re-encoding by another tool
  still holds the footage before the cut and only hides it. The first part of a split, and a Bulk Cut that trims only the end,
  showed it again and played its sound. It now stays hidden.
- **A recording that starts mid-stream is split where you asked.** A TV or stream capture (`.ts`, and the same in `.mkv`, `.mov` or
  `.mpg`) often begins between two keyframes. Split into all its parts, every part after the first began one keyframe late, up to
  several seconds, or the split failed. The parts now start on their keyframe. Exporting only some parts was already right.
- **An Exact cut keeps every sound track as your file has it.** A video with two different sound tracks (AAC stereo beside
  AC-3 5.1, as HandBrake's passthrough presets write) came out with the second track broken, reported as done. Exact cuts also
  repeated about a tenth of a second of sound shortly after the start. The sound is now copied, not re-encoded.
- **A WMV is cut where you asked, and can be split into all its parts.** Every part after the first began one or two keyframes
  early, up to a few seconds of footage from before the cut, in Split and in Bulk Cut, and was reported as done. Splitting a WMV
  made by Windows into all its parts failed. Parts now start on their keyframe, with their sound. A Bulk Cut row set to Exact
  is cut on the nearest keyframe for a `.wmv`, and says so before you press Run.
- **The first part of a split keeps its opening when a file starts before zero.** Exporting only some parts (a Bulk Cut that
  trims only the end included) could drop the start of part 1: the sound of a file whose sound begins ahead of its picture,
  or the first seconds of a TS recording whose clock wraps round.
- **A long tooltip is no longer cut off.** Tooltips longer than about 50 characters lost their end instead of wrapping onto a
  second line.
- **Exact cut keeps a phone's portrait video the right way up.** A rotated video came out sideways after the first couple of
  seconds, and was still reported as done.
- **Exact cut no longer writes a broken file from some older formats.** Some MPEG-4 (Xvid, DivX) and MPEG-2 videos, 4:4:4
  AV1 videos and `.avi` files came out with a broken picture after the first couple of seconds, or with the sound out of
  step, and were still reported as done. These, and VP8, are now cut on the nearest keyframe for every cut, one that only
  shortens the end included, and the row says why before you press Run. H.264 in `.mp4` and `.mov`, and VP9 and ordinary AV1
  in `.mp4`, are still cut exactly.
- **The app could close by itself, with no message, after a video in the preview was closed or replaced.** The preview's player
  left its sound objects to be cleaned up later, sometimes in an order that crashed the whole app. The
  preview now plays its sound through another part of Windows (WinMM), which is closed with the video. Sound may come up to
  about 0.05 s later than before; the picture and your cuts are unchanged.
- **One part of an MKV, or a Bulk Cut of one, no longer starts with footage from before the cut.** It happened where two
  keyframes are very close together (a quick scene change), or when the last part is only a few frames long: the part began up
  to a whole keyframe group early and was still reported as done. Chapters inside such a part now stay in their place too.
- **The first part of an FLV or AVI no longer loses its first second or two.** Exporting only that part, or a Bulk Cut that
  removes only the outro, skipped the start of many of these videos and was reported as done.
- **A part that comes out with no picture is reported as a failure.** It used to be saved, about 1 kB of nothing, and shown as done.

### Security
- **The FFmpeg inside the app is now one named build, checked before it is used.** A build of the app took whatever
  FFmpeg was newest that day, unchecked, and nothing said which one a release carried. It is now FFmpeg n7.1.5-12,
  refused unless the downloaded file is exactly that one, and each package names it in `ffmpeg/ffmpeg-build.txt`.
  The old download address had also stopped working: the publisher no longer makes new builds of FFmpeg 7.1.

## [1.3.0] - 2026-12-23

The first release since 1.1.0. It also carries everything listed under 1.2.0 below, which was prepared on 2026-09-02 but never published.

### Added
- **Bulk Cut: drag a saved cut profile's chip to reorder the profiles.** A gold bar shows where it lands, the bar scrolls at its
  edges, and the new order is kept after a restart. Until now the chips stayed in the order the profiles were first saved.
- **Bulk Cut: rename a saved cut profile in place.** The **✎ Edit…** window now has the profile's name at the top: type a new
  one and click **Rename** (or press **Enter**). The profile keeps its place in the list, its intro and outro and its picture.
  Until now a new name meant saving the profile again under it and deleting the old one, which moved it to the end of the list
  and lost the picture. A name another profile already has is refused, and if the picture is open in another program nothing
  is renamed and the screen says so.
- **Bulk Cut: move a saved cut profile's intro and outro by a few seconds — ✎ Edit….** Select a profile's chip and click
  **✎ Edit…** (right after **Apply to all**): a small window opens with the intro and the outro of that profile and six buttons
  for each, **-10 -5 -1 +1 +5 +10** seconds. **+ cuts more and - cuts less** on both rows, each click is saved at once and the
  profile keeps its place in the list, and **Revert** puts back what the window opened with. Until now the only way to change a
  saved profile's cut was to apply it to a row, fix the row by hand and save it again under the same name. A change moves the saved
  profile only: videos you already applied it to keep their cuts until you press **Apply** again, and the profile's picture is not
  re-taken at the new intro.
- **Run in Bulk Cut can be pressed while videos are still scanning.** The run waits for the videos it will cut — the status
  line says `Waiting for scans… (N left)` and Cancel stops it — then starts by itself. It cuts the ticked videos that had a cut
  when you pressed Run; one given a cut while it waits, or added then, is left for the next Run, and the summary says so. A video
  whose scan shows it cannot be cut is left out with its reason on the row. Exact cut, Replace originals and Overwrite cannot be
  changed while a run waits or runs.
- **The Bulk Cut Profiles card folds to its title line, and stays that way.** Click **Profiles** (the chevron beside it) and the
  card shrinks to one line, *▸ Profiles · 3 saved*, so the preview and the list get the height back; click it again and everything
  is as before. The app remembers the choice for next time, a first launch shows the card open, and nothing but your click ever
  folds or opens it. A Save box that is open when you fold is closed without saving. The profiles, their pictures and the buttons
  themselves are unchanged.
- **Applying a profile re-takes its small picture at full size.** Most profiles saved by older versions have
  64–96-pixel pictures. When you apply such a profile, the app now grabs a new 640-pixel picture from the video you
  applied it to, at the profile's intro cut, and says so under the apply line — *Picture for "…" re-taken at full
  size from episode01.mkv — the old one is kept*, with a **Show old picture** button. The old picture is never lost:
  it is copied to `%LOCALAPPDATA%\VideoSplitJoiner\profile-thumbs\replaced` first. A picture that is already sharp
  (320 pixels or wider), one that cannot be read, and a profile with no picture are never touched, and nothing but an
  apply ever re-takes. On an existing library the hover cards grow as their pictures are re-taken.
- **Bulk Cut can clear its own list after a clean batch.** A new **Auto-clear list** checkbox, just before
  *Replace originals*, takes every video the batch trimmed out of the list once it completes with no failures, so
  the list is ready for the next set — and unlike *Clear all*, it keeps the batch's report on screen: what was
  trimmed, what went to the Recycle Bin, and a working **Open folder**. The report also says what the rows used to:
  `Cleared 3 from the list — their originals are still on disk` when you keep originals, and which videos Exact cut
  had to cut on a keyframe instead. Videos that were not in the run stay, and so does — with Auto-delete on — an
  original another program was holding, unticked so the next Run leaves it alone; pressing ✕ Delete originals on it
  adds the result to the report instead of replacing it. A batch with any failure clears nothing. Off by default;
  remembered. (Its first version kept every row whose original was still on disk, which in the default mode meant it
  cleared nothing — reported as T-183, fixed by T-185 before release.)
- **Hover a profile to see its picture properly.** The profile chips show their picture at 28 pixels,
  which is too small to tell two frames of the same show apart — so choosing by picture, which is why the
  bar exists at all, only half worked. Hovering a profile now opens a card showing the picture at **320
  pixels**, with the profile's full name (the chip trims it) and the intro/outro it would apply. It waits
  a moment before appearing, so sweeping across the bar does not flash cards at you, and it stays up as
  long as you keep the cursor there instead of vanishing after five seconds. A profile with no picture
  still gets a card — just the name and its values, with no empty frame.
- **Profile pictures are now all stored at the same size.** Pictures captured from a video were saved at
  96 pixels wide while pictures you *uploaded* were stored at whatever size they happened to be — on this
  machine, six of eleven were 64 pixels — so how sharp a profile looked depended on how its picture had
  been made, with nothing explaining why. Every route now stores at 320. Pictures already smaller are left
  exactly as they are rather than being blown up, and existing profiles keep what they have.
- **Split can reclaim its source file.** A split *multiplies* disk usage — cutting a 4 GB recording into
  six parts leaves 8 GB where 4 GB was, and the source is the one file you no longer want. Bulk Cut could
  already clean up after itself; Split now can too. A **Delete original** button appears once the split
  finishes, names the file and its size, and sends it to the Recycle Bin — never a permanent delete.
  It is offered **only when every part the split produced is on disk and non-empty**: if any part is
  missing or empty, the source is the only copy of that footage left, so nothing is deleted and the app
  says so. It sits at the far opposite end of the row from Run, so it never appears under the cursor of
  someone pressing Run.
- **Split can do it automatically too**, with the same two checkboxes Bulk Cut has: *Auto-delete source*
  and, behind it, *and empty bin*. Both are off by default and remembered separately from Bulk Cut's —
  arming one screen never arms the other. A split that produced an incomplete set of parts still deletes
  nothing, the second box cannot be armed on its own, arming it asks once and says that emptying the bin
  removes files other programs deleted too, and turning auto-delete back off disarms it again. The
  footer says in red what is armed *before* you press Run — and says "Recycle Bin" rather than
  "permanent" while it is still recoverable.

### Changed
- **Bulk Cut: the scope of "set at playhead" is the button, not a tick box.** The two buttons under the preview and the
  remembered **Apply to all ticked videos** box are replaced by four buttons: **Set intro-end → this video**, **Set intro-end →
  all ticked**, **Set outro-start → this video** and **Set outro-start → all ticked**. A "this video" button changes the video you
  are previewing only. An "all ticked" button writes just the part it names on that video and on every other ticked one (the
  outro is measured from the end of each file, so videos of different lengths keep the same tail) and leaves the other part of every
  row as it was — setting the intro-ends of a batch no longer wipes outros you set one by one. The ⧉ **all** button on a row and
  **Apply to all** on a profile still copy the whole cut. The old setting is gone; a settings file that still holds it loads as
  before.
- **Bulk Cut: selecting a video opens it at its intro-end.** The preview shows the frame you chose with the playhead already on
  the time in the row's IN field (not the keyframe it snapped to), paused, so you can see and fine-tune the cut you set instead of
  starting from 0:00 each time. A video with no intro-end still opens at the start.
- **Pictures of MP4 and MOV videos are drawn a little faster.** A hover picture, a Bulk Cut chip and a profile picture no longer wait for
  ffmpeg to analyse the first frames of the file, when the file starts at time 0 (nearly every phone and camera clip): 0.23 s to 0.21 s
  for a chip of a 4K H.264 video, a ten-picture sweep of the scrub bar 2.8 s to 2.5 s (one run on a test machine). A file that starts
  later (the first part of a split, an offset MOV, a transport stream named .mp4) is grabbed as before, and a picture that does not come
  out is asked for again the old way, so the pictures of ordinary MP4 and MOV files are the same ones as before.
- **The piece an Exact cut re-encodes is made 1.5 to 1.9 times faster.** Exact re-encodes the few seconds between your cut and the
  next keyframe and copies the rest. That piece is now encoded with x264's `veryfast` setting at a quality factor chosen so that
  it scores no more than half a decibel below the old piece (it scored equal or better on every kind of test video measured: plain,
  4:4:4, 10-bit, textured and screen-like; only a picture of two flat levels, which the old piece copies almost exactly, can score
  lower, and it stays far above anything the eye can tell apart), and its profile is never lower than the video's own. On a 4K test video: 1.59 s to 0.90 s at 10.5 s, 5.23 s to 3.00 s for a 7.5-second
  piece in a video with a 10-second keyframe gap. The piece is about half as large again, which does not matter at this length. The
  batch bar and *~Ns left* weigh the piece accordingly.
- **The profile hover card shows the picture at its own size and says where the profile cuts.** The card was a
  fixed 320 pixels, so a 640-pixel picture showed at half its size. It now follows the picture — one picture pixel
  per screen pixel, from 320 up to 640 pixels wide, a 4:3 or portrait picture whole with bars — and states the cut
  in words at a readable size: *Intro  cuts at 00:32.0* / *none — keeps from the start*, *Outro  cuts 01:30.0 before
  the end* / *none — keeps to the end*, with the times in gold.
- **Cut profiles are a bar you click, not a dropdown you open.** Profiles can carry a picture, and the
  old picker hid every one of them behind a closed list — so you chose by name and only saw the picture
  afterwards. They now sit in a bar you can see at a glance; click one to select it, and the
  *Apply to selected* / *Apply to all* buttons work exactly as before. Clicking a profile only selects
  it — it never applies anything on its own, because applying rewrites cut points — *Apply to all* rewrites every ticked row.
- **The profiles bar shows your profiles instead of hiding them.** The bar takes the **full width** of
  its row and the profile chips **wrap onto new lines** instead of running off its edge — hiding them
  would defeat the point of showing pictures at all. The buttons that act on a profile sit on their
  **own row underneath**, where they get the full width too and wrap in turn instead of being squeezed by
  whatever the bar left them.
- **…and a long profile list still cannot push Run off the screen.** The bar lives in the header, and a
  wrap with no limit grows the header by 154px on a small window and pushes **Run 74px off-screen**. So
  the chip list is bounded at two rows and scrolls **downward** past that — "too many profiles" degrades
  into scrolling, on the axis where it costs nothing. A single 300-character profile name can no longer
  take a whole row to itself either.
- **The Bulk Cut footer has room to breathe.** Eight controls and three status notes had ended up on one
  line, added a feature at a time, so the row you use to arm the irreversible options was the most
  crowded thing on the screen. The output options now get their own full-width row above the buttons,
  and the three destructive ones — *Replace originals*, *Auto-delete originals*, *and empty bin* — sit
  together at the end instead of being interleaved with the ordinary settings. Nothing moved that you
  press: Run stays where it was, and *Delete originals* stays at the far opposite end from it.

### Fixed
- **A batch bigger than the Recycle Bin no longer loses its first originals.** Windows makes room by deleting the oldest
  items for good, while the screen said every original was in the bin. An original that would push out ones the app has
  sent there since it was opened now stays on disk and is named with the reason. With **and empty bin** ticked, a clean
  run still removes them all.
- **A frame step forward on the last frame stays on it.** It showed the frame before, on MP4, MKV and `.ts`. Each press of
  a held step key now counts too: some could be lost.
- **A seek to the end of a variable-frame-rate video shows its last frame.** Where the last frames were much shorter than
  the average one, jump to end and a seek to the end or past it stopped on the frame before.
- **A seek to the end of a `.ts` shows its last frame.** When the sound did not run past the picture, H.264 and HEVC
  `.ts` files stopped one frame short: on the end, past it and with jump to end.
- **`.mpg` and `.vob`: Split into all parts works, and keyframes are listed where their picture is.** For many of these files
  a split into all parts failed ("got fewer segments than planned"), and keyframes were listed 0.1 s before the picture they
  belong to. One part exported on its own now ends like a part of an MP4 can: with a picture or so past its end.
- **Cut profiles: a picture whose name holds `%41` is read from itself.** A picture named like `photo %41.png` was read as
  `photo A.png`: the profile could be given that other picture, or the picked one was stored without being shrunk.
- **The preview of an HEVC `.ts` now shows the right picture after a seek or a frame step.** The time was right but the
  picture was often broken or from somewhere else in the video, both further in and in the first few frames. On a big file,
  a seek made while the keyframes are still being indexed can show a broken picture; once they are indexed the picture is
  drawn again by itself.
- **Bulk Cut: the footer and Run bulk cut stay on screen in a small window.** At the smallest window size, with saved
  profiles on the card, the output options and **Run bulk cut** were pushed off the bottom. Now the area above the preview
  scrolls when the window is too short for all of it, and the footer, with the message of a batch that could not run, stays
  in view.
- **Join: an output that cannot be replaced no longer leaves a large stray file.** With **Overwrite** on and the earlier
  output read-only or held by another program, the join failed and left the whole joined video beside yours under a long
  working name. A short hold is now waited out; if it lasts, the join fails, your earlier output is untouched and the
  working file is removed (or named in the error when it cannot be).
- **Clear now clears a video that is still loading.** Pressed in the split second while a new video was replacing the one on
  screen, **Clear** left the new video loaded in the preview behind the emptied screen.
- **A video that cannot be opened no longer has its error laid on the next one.** Choosing a good video right after a broken
  one could show the broken one's error for it, and now and then left its preview blank.
- **Join: dragging a clip row now reorders the list.** Dragging a row showed the no-entry cursor and nothing moved; only
  the ▲ ▼ buttons worked. A press on a row's ▲ ▼ or Remove button no longer starts a drag, so a shaky click stays a click.
- **A `.ts` or `.mpg` whose sound runs past the picture now shows the picture's last frame when you go past it.** A
  jump to the end, a click past the picture or a step back from there showed the frame before the last one.
- **Letting go of the scrub bar close to where the preview is still seeking now lands where you let go.** A release,
  a drag or a jump within a quarter of a second of a seek still running was ignored, and the preview stayed on the
  earlier frame.
- **The first seconds of a `.ts` or `.mpg` video can now be previewed.** Jump to start, Stop, a click or a drag there and
  a step back one frame left the old picture on screen, landed a keyframe late or showed the wrong picture. The preview now
  reads that stretch from the start of the file. Cuts were never affected.
- **Play at the very end of a video no longer leaves the button stuck on "Pause".** Nothing is left to play there,
  so the button stays "Play".
- **A frame step pressed during playback now steps.** The first press only paused, and the button went on reading
  "Pause". Play or Pause pressed right after a jump, a jog or Stop is no longer lost either, which could leave the
  button on "Pause" with the video still; nor is anything pressed right after Play, which could leave the video running
  under a "Play" button.
- **A cancelled Split or Join no longer leaves temp files behind when something holds them for a moment** (a virus scan
  touching a fresh file, for one). The delete is now tried again for about a second, as the Exact cut already did.
- **Split no longer empties the Recycle Bin when it did not put your source there.** With both delete boxes ticked, a source
  that was moved, or on a drive or share that dropped, while the split ran made the app empty the whole bin although
  nothing of yours had gone into it. The bin is now emptied only when Windows confirms the source went into it. A
  source that leaves while it is being deleted is reported as no longer there instead of "Sent … to the Recycle Bin".
- **Times on a `.ts` video now count from the start of the video.** The preview opened at 00:01.4 and showed a length
  shorter or longer than its timeline; a click on the timeline could cut a second early, the part list named the wrong
  times, and a cut placed in the last 1.4 s was silently dropped. The preview, markers, parts and profiles now all start
  at 00:00.0 (also `.m2ts`, `.mts` and `.mpg`). A cut profile saved from a `.ts` with "set at playhead" before this
  version holds times about 1.4 s off: save it again.
- **Join no longer writes over a video you add while a join is running.** With **Overwrite** ticked, adding a video that
  had the output's name let the finished join replace it. The join now takes a numbered name (`_2`), says so on the
  result line, and your video stays as it was. With Overwrite off, a file that appears at the output name during a join
  is left alone the same way.
- **Bulk Cut no longer writes over a video you add while a run is going.** With **Overwrite** ticked, dropping an existing
  `…_trimmed` video into the list during a batch let a later trim replace it. That trim now takes a numbered name
  (`_trimmed_2`) and your video stays as it was. Each new output is now written under a temporary `.vsj-new-…` name in its
  folder and takes its own name once it is complete.
- **The preview shows the full length of a video whose sound runs past its picture** (common in screen recordings, camera
  clips and timelapses). The timeline used to stop where the picture ends, with the waveform squeezed to fit. You can now
  place the playhead anywhere up to the end of the sound; the last frame stays on screen there. The sound past the picture
  is still not played, and a line under the player says where playback stops.
- **A jump made while the preview is playing now lands.** Pressing a skip button during playback could leave the old frame
  on screen.
- **A file the Recycle Bin cannot take is no longer deleted for good.** On a network share, on a drive whose Recycle Bin
  is turned off, or with a video bigger than the Recycle Bin, Windows deleted the original outright while the app said it
  was in the bin. It now stays where it is and the app says why. This covers Delete originals, Auto-delete, the Split
  screen's Delete original and Replace originals, where the old file stays beside the new one as `.vsj-original`.
  Replacing that video again keeps the older copy too (`.vsj-original-2`) instead of deleting it.
- **A thumbnail is no longer lost when a virus scan or the search indexer holds the new picture for a moment.** The app gave
  up after about a tenth of a second; it now keeps trying for a second.
- **A cancelled Exact cut no longer leaves a `.vsj-smartcut-…` folder beside your video.** The cancelled ffmpeg, or a virus
  scan, could still hold a file at the moment the folder was removed, and the removal was tried only once. The app now waits
  for ffmpeg to exit and keeps trying for a little over a second.
- **Bulk Cut no longer empties the Recycle Bin when it put nothing in it.** With both delete options ticked, a finished batch
  emptied the whole Recycle Bin even when none of its originals went there (they were still in use, or there were none to
  remove), taking other programs' deleted files with it. The bin is now emptied only after at least one original actually went
  into it, whether the delete step put it there or **Replace originals** did.
- **The preview player no longer takes a video that was replaced while it was still opening for the new one.** Switching quickly
  between videos could let the first video's late "ready" signal stand in for the second's, and a seek sent before the player could
  take one was dropped without a word. The player now reports ready only for the newest open and holds a seek until it can take it.
  This is the player Split, Join and Bulk Cut share.
- **The preview opens the video you asked for when you switch away from one and back while it is still loading.** Choosing a
  video, another one, and the first again quickly could make the preview treat the first video's loading signal as the new one's,
  so a seek to the row's intro-end was sent too early and the playhead jumped back to 0:00. Separately, the preview could stay
  empty when a video was chosen in the few milliseconds after the previous one finished loading: it now asks again, and says so if
  it still cannot open the video.
- **The right end of the scrub bar shows a picture.** Hovering the very end of the bar asked for the picture at the end of the file,
  where a video has no frame, so the popup stayed empty and ffmpeg ran twice for nothing (a 12-second test video: no picture and two
  runs at the end; now the picture of its last second, in one run). The hover now asks for the last tenth of a second before the end,
  in the player's bar and in a Bulk Cut row's bar alike, and asks for nothing while the length of the video is not known yet. A video
  whose sound outlasts its picture by more than a second still shows no picture over the stretch after its last frame, as before.
- **A part of a phone-style MP4 or MOV video no longer starts one keyframe early.** A video whose frames are not evenly spaced (a
  phone or screen recording that drops frames) and that has B-frames, the usual kind from a phone, had the parts of a selection of
  parts, the lossless rows of Bulk Cut and an Exact cut that only trims the end begin on the keyframe before the one the plan shows.
  On a test video with 2.5 s between keyframes a part planned for 180 frames held 242 and began on the previous keyframe's picture,
  and an end-only Exact cut planned for about 140 frames held 202 and was reported done. ffmpeg's seek to a keyframe's own time lands
  on the keyframe before it in such a file, and what a seek lands on depends on the file, so the cut now asks ffmpeg's own reader
  (one short read of a few packets, about a tenth of a second per part): it keeps the keyframe's time when a seek there lands on the
  keyframe, and otherwise looks for a slightly later time that does (a few steps from 0.04 s past the keyframe, then the last time
  before the next keyframe or the end of the cut, then halving between the last time that lands early and the first that lands late).
  A first version aimed at the middle of the keyframe's group of pictures by a rule on the times; a review found it landing a whole
  group late on a screen-recording-style video with long idle stretches, so nothing is assumed from the times any more. On 46 test
  videos (10, 24 and 30 fps, 0.2 to 6 s between keyframes, no B-frames, the default number of them, three and five, some with 15 or
  40 % of the frames dropped at random, some not, four of them bursts of frames with long idle stretches) the old aim landed early
  on 119 of 288 keyframes; the new one on none, and every keyframe found an aim, after 2.3 questions on average. Of 816 end-only
  cuts the old aim gave the wrong number of frames on 343; 767 are right now, 48 end so soon after the keyframe (0.05 to 0.4 s,
  40 of them under 0.2 s) that the first time that lands is after the end, and 1 is a different fault (below). When no aim fits, a
  part of a selection of parts says so (*Part N may not start on its keyframe at T s*) and an end-only Exact cut takes the lossless
  cut (*frame-exact cutting is not supported yet for this video's timestamps*). A full split, Matroska and transport-stream files
  were right before and are unchanged. An Exact cut that re-encodes the start of such an MP4 or MOV video is still refused
  (*frame-exact cutting is not supported yet for this video's keyframe type*) and takes the lossless cut: of 228 Exact cuts on
  random and jittery frame-drop test videos 204 were refused and wrote nothing, and the 24 that were cut hold the source's own
  frames. Not fixed here: an end-only cut of a video of short bursts of frames and long idle stretches that ends in the idle stretch
  can lose frames of the burst or carry stray frames of the next one (a cut planned for 30 frames of a burst wrote 19 on one test video,
  one planned for 8 wrote 3 on another); that is the end of the cut, not its start, and it was so before. Not measured: recordings
  from real phones, HEVC video other than one test file, and a build for Linux.
- **An Exact cut of a video with a subtitle, a cover picture or a timecode track no longer fails.** A phone or screen recording
  with a text track, a music video with cover art, or a camera file with a timecode track ended its Bulk Cut row *Failed* whenever
  the cut did not start on a keyframe (*Exact cut failed while re-encoding the leading fragment*, or *while joining the fragments*),
  while the lossless cut of the same file worked. Such a file now takes the lossless cut and the row says why, before Run and after it: *exact cut unavailable (frame-exact cutting
  is not supported yet for videos with subtitle, cover picture or data tracks) - cut snapped to the nearest keyframe*. Every track is
  still in the cut file. A frame-exact cut of such a file is not done yet; a video with a second audio track is not affected.
- **A video whose keyframes could not be read once can be opened again without restarting the app.** The keyframe list of a
  file is read once and shared by every screen that asks for it at the same moment. When that read failed at once (for example a
  file on a network share that was unreachable, then came back), the failure could stay remembered, and every later request for that
  file got it back until the app was closed. The next request now reads the file again. Found by a test that failed on 2 of 3 full
  runs rather than reported; the window is a few milliseconds, so most failures were never affected.
- **A picture that was cut off while it was being saved is never shown.** The hover picture, a Bulk Cut chip and a profile picture are
  now saved under a temporary name and given their real name only when complete. A picture whose saving was stopped (the pointer moved on
  and the grab was cancelled), or failed after writing part of it, or left an empty file, used to be handed back at the next request for
  that second and kept until the file was cleared. It is now taken again. Found in a review rather than reported: with the real ffmpeg,
  stopping a grab at the instant its file is created left an empty file in about 1 try in 250; a half-written one did not occur. An empty
  file an older version left is replaced; a half-written one it left is not detected.
- **Splitting chosen parts of an MKV file starts each part on its keyframe.** When you select only some of the parts
  (or a Bulk Cut row keeps the middle) of a lossless split, a part of an MKV recorded with B-frames (what most recorders write)
  began one keyframe interval early: 150 frames were written where 120 were planned, on a test video with a keyframe every second.
  Splitting every part at once, MP4, MOV and transport-stream files, and MKV or WebM files with no B-frames (VP9, AV1) were already
  right. The part now starts exactly where the cut marker shows. A part that starts on a keyframe less than about 0.13 s from the
  next one, or on the last of the file when the last keyframe is under four frames from the end, can still start early.
- **The hover picture on a transport stream (.ts, .m2ts, .mts) shows the frame under the pointer.** It showed the next keyframe,
  up to a whole GOP late (frame 60 for a hover at 1 s on a clip with a keyframe every 2 s, where frame 30 is right). The hover
  now starts its seek a few seconds early and trims to the hovered time. It costs about 0.3 s more per grab on a 4K stream,
  and a keyframe interval longer than 3 s still shows the next keyframe. MP4, MOV and MKV are unchanged.
- **Splitting into a folder whose name contains a percent sign works.** A folder such as `100% done` made the single-pass split
  fail with an ffmpeg "Invalid segment filename template" error before any part was written. The percent sign is now kept literal,
  and the parts are written into that folder as usual.
- **A split near the very start of a transport stream (.ts, .m2ts, .mts) no longer shifts every part.** A cut placed in the
  first couple of seconds snaps to the first keyframe, which is the start of the file; it was kept as a boundary, so the first
  part came out empty in the plan and the files that were written did not match their rows (parts of 60, 60 and 180 frames
  against 0, 120 and 180 planned, on a 10-second test stream). Such a cut is now dropped, with a warning, the Split screen's list of
  parts shows only the parts that are written, and they are written as planned. In Bulk Cut an intro that snaps there with no outro is a skipped no-op row.
- **An Exact cut that trims only the end now keeps the end you set.** When the intro sat on a keyframe (or at 0) and the outro
  inside a group of pictures, the cut quietly fell back to the keyframe-snapped lossless cut and the outro moved to a
  keyframe, while the Bulk Cut row still showed the outro you set (measured on a 12-second test video with a keyframe every
  2 s: an intro of 4 s and an outro of 9.1 s came out 6.08 s long instead of about 5.1 s, an outro of 11.3 s from 2 s came out
  8.08 s instead of about 9.3 s). Exact now copies the video from its keyframe to the outro in one pass, with no re-encoding,
  so the file ends where you set it, plus up to two frames on a video with B-frames. A video Exact cannot cut (HEVC, .mkv,
  .webm, .ts and the like) still snaps to a keyframe, and the finished row now says so when the outro is the part that snaps. So does
  a video that carries subtitles, a cover picture or a data track (an iPhone or GoPro recording): its tracks cannot be copied
  to an exact end yet, so it keeps the keyframe cut with all its tracks, and the result says the end moved.
- **An Exact cut on an open-GOP H.264 video no longer writes a file that breaks after the joint.** Some H.264 videos (x264 with
  its open-GOP setting, and some cameras) mark keyframes that are not independent pictures. The part Exact copies from such a
  keyframe refers to frames before it, so the file came out with decoder errors and lost frames at the joint while the row said
  it was done (measured on a 12-second test video: 2 decoder errors and 8 of 200 frames lost after the joint; about 650 errors on
  a harder one). Exact now
  checks the keyframe the copied part starts at and, when it is not an independent picture, cuts on the nearest keyframe instead
  and says *frame-exact cutting is not supported yet for this video's keyframe type*; the Bulk Cut row says it before you press
  Run. Videos whose keyframes are all independent pictures (what the default x264 settings and most editors write) are cut
  exactly as before. The check is one short read of the keyframe, 0.1 to 0.25 s on a 4K file.
- **A 4K MP4 or MOV is ready to cut the moment it loads.** The list of keyframes that cuts snap to was found by reading
  the whole video file, so on a big 4K file the Split screen (cut snapping and Preparing), a Bulk Cut batch (its rows
  become runnable) and an Exact cut each waited for a read of every byte first: 0.6 s and 861 MB on a 2-minute 4K test
  video, 3.2 s and 4.3 GB on a 10-minute one, and an estimated 24-30 s for 4.5 GB on a spinning disk (calculated from the bytes, not measured). For MP4 and MOV files (the
  format of nearly every phone and camera) the list is now read from the index the file already carries (125 KB on the
  2-minute video) and ffprobe checks the first and the last keyframe instead of reading all of the file: 0.07 s and 30 MB
  on the 2-minute and the 10-minute video alike, so *Split enabled* comes 0.16 s after the load instead of 0.66 s and 3.3 s,
  and the 3 rows of a Bulk Cut batch are runnable in 0.4 s instead of 0.9 s. A file whose index is not read exactly as
  ffprobe would read it (a fragmented MP4, a codec other than H.264 or HEVC, an unusual edit list, a damaged or cut-off
  file), an MKV or TS file, and a file whose first or last keyframe ffprobe does not confirm all take the whole-file read
  they always took, so the list is the same either way. Compared with ffprobe on 421 ffmpeg-made files with no difference among the ones it read, including phone-style
  trimmed copies, a video that starts late, a Join's output and a file over 4 GB with 64-bit offsets.
- **An Exact cut costs the same wherever the cut is, and its bars move while it runs.** The re-encoded start of an Exact cut
  decoded every frame from the beginning of the file up to the cut point, so the work grew with the position: on a 2-minute 4K
  test video a 1.5 s start took 2.4 s at 10 s, 14.5 s at 104 s (769 MB read, 89% of the file) and on a 10-minute one 66 s at
  540 s (3.9 GB read). It now starts reading at the keyframe before the cut: 1.5 s, 1.5 s and 2.8 s, 24 MB each. The frames
  are the same for an ordinary (closed-GOP) video: built both ways, the two starts decode to identical frames, with the same
  audio packets and timestamps (checked on 2 s and 10 s keyframe intervals, at cut points from 3 frames before a keyframe to 3
  after and between frames, on a video the app's Join wrote and on a MOV whose video starts behind an empty edit). A video whose
  keyframes have leading pictures (some open-GOP H.264 and MPEG-4 files) loses frames from a cut point a frame or two before a
  keyframe with the new start, so the app now compares the re-encoded start with the video and, if it is not the same frames,
  cuts that row on the nearest keyframe and says so on the row. And an
  Exact batch no longer looks frozen: each row's bar moves through the re-encode and then the copy instead of sitting at zero
  and jumping, and the batch bar, the taskbar button and the *~Ns left* text move with it, the re-encode weighed by what it
  costs (a row with a short kept range used to barely move the batch bar while its re-encode ran). The row's bar never goes
  backwards and reaches the end only when the file is in place; how far into a row the re-encode ends is an estimate, good to
  within a factor of two or three of the Exact part (seconds in absolute terms).
- **An Exact cut now keeps its joint in time, and is written once.** With **Exact cut** on, the part of the video after
  the re-encoded start landed about 75–80 ms late on a video with B-frames: the first kept frame sat two to three frames
  after the re-encoded part ended, the kept video started after its audio, and a full decode of the result could print
  `non monotonically increasing dts` lines. The kept part is now read from the source in the same pass that joins it to
  the re-encoded start, so an Exact cut is one ffmpeg run fewer and the kept bytes are written once instead of twice
  (on 4K test videos, 634 MiB less written for a kept middle of a 2-minute video and 3.98 GiB less for one of a
  10-minute video). Checked frame by frame and on the timestamps, on a B-frame H.264 video with a 2 s and a 10 s keyframe
  interval, for a cut from the start point to the end and for a kept middle, with cut points on a frame of the video and
  between two frames: the first kept frame lands where it should, the audio runs on across the joint, no frame is lost
  or repeated, and a full decode prints nothing. A cut point between two frames now starts the cut on the first frame at
  or after it, at most one frame later (33 ms at 30 fps; a cut point within 10 ms after a keyframe is cut on that
  keyframe, as before); before, such a cut either put the kept part up to 33 ms off or repeated one frame. A video
  that has no frame for a while after the cut point (its picture stops while its sound goes on) is no longer cut at the
  picture's return with the sound in between silently dropped: it is cut on the nearest keyframe and the row says why.
  A cut point 10 to 33 ms before a keyframe could produce a file with sound and no picture, reported as done; it now
  becomes the lossless cut on that keyframe. `.ts`, `.m2ts` and `.mts` files, `.mkv` and `.webm` files, and any other file
  whose timestamps do not start at zero can no longer be cut exactly this way (on a `.ts` the old way started the kept
  part one keyframe interval late; on an `.mkv` it wrote a whole extra keyframe interval of frames): they are cut on the
  nearest keyframe, the row says why before you press Run, and the Exact note names the file types. The file's name counts
  as well as what is inside it: an MP4 renamed `.mkv` (or cut into a `.mkv`, `.webm`, `.ts` or `.m2ts` output) used to
  come out as a corrupt file reported as done, and is now cut on the nearest keyframe too. HEVC still falls back to the
  nearest keyframe, as before. (Two limits found at review and not built here are fixed since: the open-GOP H.264 case, see
  the entry on open-GOP videos above, and the variable-frame-rate video, see the entry on phone-style MP4 and MOV videos at the top
  of Fixed.)
- **A split part now starts on the keyframe the plan shows.** On a video with B-frames — what x264, x265 and OBS
  write by default — every part of a full split ended one keyframe interval late: cuts at 3 s and 6 s on a video
  with a keyframe every second gave parts of 4, 3 and 3 seconds instead of 3, 3 and 4, and a short clip whose last
  cut landed on its final keyframe failed to split at all (*fewer segments than planned*). The same happened to a
  video whose picture starts a few milliseconds after its sound, such as one the app's own Join wrote. On `.ts`,
  `.m2ts` and `.mts` files, whose timestamps start about 1.4 s in, a split of selected parts and every lossless Bulk
  Cut row started one keyframe interval late, and a part from the start ran about 1.4 s past its end. Every part now
  starts on its planned keyframe, checked frame by frame against the source, and the split is still a pure copy:
  only the times ffmpeg is told to cut at changed. Two limits stay: on a video with B-frames, a part that has an end
  can keep two or three frames past it (T-220); and on a `.ts`, `.m2ts` or `.mts` file, a cut placed near its very start
  (before its first keyframe or closer to it than to the next one) snaps to the file's first keyframe and is kept as an empty first part, so a full split still
  starts the second part one keyframe interval late. Files from earlier versions are valid, but a boundary may sit one
  keyframe interval from where the plan showed it; re-split or re-cut from the original if the exact boundary
  matters.
- **Bulk Cut's options now all remember how you left them.** *Overwrite existing output*, *Exact cut* and *Replace
  originals* reset to off every time the app started, while the other options at the bottom kept their setting.
  All of them are remembered now. Replace originals still asks before every batch, and while *Overwrite* is on the
  footer says in red that existing `_trimmed` files will be overwritten — it has no undo.
- **Applying a cut no longer skips the rows that are still scanning.** On Bulk Cut, a profile apply, a row's ⧉
  copy and setting a cut at the playhead for every ticked row all quietly passed over any file whose
  keyframe scan had not finished — with the buttons enabled. Drop 20 files, apply a profile while 17 still
  scan, and the app said `Applied to 3 row(s).`: the other 17 were untouched, and nothing said why. A row now
  takes the cut as soon as its length is known. Its cut reads `→ snapping…` until the scan lands, and **Run
  still waits** for that, so nothing is ever cut at a provisional time. The apply line now says what happened
  to each row: `Applied to 20 row(s) · 19 waiting for their scan`, `… invalid (red when their scan
  finishes)` for a cut no snap can rescue, and `… not loaded, skipped` for a file that has not been read yet.
- **Exact cut now reaches videos you add after switching it on.** The switch only reached the rows already in
  the list. A video added afterwards was still judged on its keyframe-snapped cut — so a coarse-keyframe video
  whose intro snapped back to the start was dropped from the batch as "nothing to trim yet", although Exact
  would have trimmed it — and it showed snap notes (`→ snapping…`, `→ 00:44.0 (−1.0s)`) for a snap Exact never
  makes. The same went for an outro added later to any row. Every row and every outro now follows the switch
  from the moment it appears.
- **A row's cut-point frames now show where the cut will actually land.** Under **Exact cut** the small frame
  beside each handle showed the nearest keyframe — up to a few seconds from where Exact cuts — and a drag within
  one keyframe gap did not update it at all; now it shows the frame at the time you set, and moving the handle
  always updates it. Switching precision updates the frames too, instead of leaving the other mode's picture up.
  In the default lossless mode, a row whose keyframes are still being read keeps its placeholder until the cut
  is known, instead of grabbing a frame at a time the cut will not use and then grabbing again.
- **Profile pictures are saved sharper, and a picture too small for the hover card says so.** New pictures —
  captured, snapshotted or uploaded — are now kept at 640 pixels wide instead of 320; capturing takes no longer.
  Pictures saved before now (in practice 64–96 pixels) still fill the card, but it says *low resolution* — the
  blur is disclosed instead of looking like a rendering bug — and they are re-taken at full size the next time
  their profile is applied (see *Added*).
- **A 640-pixel profile picture could come out 64 pixels wide.** The frame-grab cache kept one file per second of
  video whatever width was asked for, so once a row's 64-pixel chip had grabbed a second, a 640-pixel capture of
  the same second was handed that 64-pixel file — and the scrub preview could show a 64-pixel frame the same way.
  The cache now keeps one file per second and width.
- **A file that is not a picture can no longer become a profile's picture.** The *Thumbnail…* chooser has
  an *All files* option, and whatever you picked through it was copied in and reported as success — no
  layer ever asked whether the file was an image. A real profile store on this machine ended up with a
  **1-byte text file** attached to a profile as its thumbnail. The app now refuses anything that is not a
  PNG, JPEG, BMP, GIF, WEBP or TIFF, says so in words, and leaves the picture you already had exactly as
  it was. A file that has been *moved or deleted* still gets its own, more useful message rather than
  being told it is not an image.
- **Split and Join now say why a dropped file did not arrive.** Bulk Cut learned this in 1.2.0; the other
  two screens still took what they recognised and discarded the rest without a word, which from the
  outside is indistinguishable from a dead drop target. Each screen says its own truth: Split
  **opens one file at a time**, so dropping five videos now tells you the other four were skipped and why
  — previously they simply vanished. Join says when a file is not a video, and when you dropped the same
  one twice in a single go.
- **The file picker now offers every format the app accepts, and explains what it cannot use.** The
  *Video files* filter still listed seven extensions while dragging accepted 26 — so an `.m2ts`, the very
  format whose absence started this, was invisible in the picker even though dropping one worked. The
  list is now derived from the same set the drop path uses, so the two can never disagree again. And a
  file chosen under *All files* that the app cannot open is refused **in words** rather than silently, on
  all three screens.
- **A dropped folder is now called a folder** — "1 is a folder (drop the files inside it)" — instead of
  "not a video file", which was untrue and unhelpful for the most natural gesture there is.
- **Clearing a screen clears its drop note.** On Bulk Cut the message stayed on screen after *Clear all*,
  so an empty list could still be insisting three files were not added.
- **The drag-and-drop log now records what actually happened.** Every drop was written down as accepted,
  even when nothing was taken — in the one file you are asked to attach to a bug report, and about the
  exact question it exists to answer (whether the app ever saw your drag at all).
- **Opening a second file on the Split screen can no longer break the split you are already running.**
  Dropping a video — or pressing Load, or using the picker — while a split was exporting quietly tore
  that export down from the inside: **the Cancel button stopped cancelling it**, its progress line reset,
  and the run itself could fail. It now declines the new file and says a split is still running. Pressing
  Run twice did the same thing, and the Run button is now disabled while a split is in progress.

- **The drag-and-drop log no longer drowns the answer it exists to give.** Windows raises a drag event per
  mouse message, and the log wrote one line per event: a real user's file held 1408 hover lines against
  ~118 actual drops, so the thing you attach to a bug report was 92% noise — and each of those lines did
  disk work on the UI thread *during* the very gesture being diagnosed. Repeated identical hover lines now
  collapse to one; a change of decision still records, and drops are never collapsed.
- **Running the tests can no longer eat your drag-and-drop log.** The suite wrote into the real log
  alongside the app — 332 of 1526 lines in one user's file came from a local test run — and because the
  log discards its older half when it fills, a test run could delete the drop line you were about to send
  before you ever opened the file. The tests now write to a temp folder of their own.

### Known limitation, now written down
- Dragging files the app recognises **none** of never reaches the screen: Windows shows a no-entry cursor
  and the app is never told the drop happened, so it cannot explain that one in words. The cursor is the
  answer in that case. This was previously documented as something the message covered; it never was.

### Internal
- A warning in any project now fails the build. Until now only Core (and the dev-only bench) built with warnings as errors, so the App
  and the two test projects could drift without anyone seeing it, and did: to 5 warnings, then to 6. Every project does now, set once
  in `Directory.Build.props`. The one warning that stays a warning is the App's "ffmpeg-shared/ not found" notice (numbered
  `VSJ0001` now), so a fresh clone that has not fetched ffmpeg still builds. Checked: a full Release and Debug rebuild and a
  single-file publish build with 0 warnings; a blocking `.Wait()` added to a test stops the build (xUnit1031); a clean checkout without
  ffmpeg builds green and shows the notice as a warning.
- A thumbnail-gate test failed at random — it waited on two wall-clock deadlines for work another thread
  had queued, so it lost whenever the machine was busy and reported the concurrency bound as broken when
  the grabs had simply not arrived yet. Both waits are now signalled from inside the lock that counts
  them. This matters more than it used to: the release gate only became capable of failing last week, and
  a gate that fails at random is barely better than one that cannot fail at all.
- The release workflow had never run — no tag has ever existed in this repo — and it held two errors that
  would each have failed its first execution: an unbraced `$env:ProgramFiles(x86)` that PowerShell parses
  as a function call, and no check that the tag being released matches the version in the build. Both are
  fixed and the workflow's PowerShell was executed rather than eyeballed, so its first real run is no
  longer also its first test. Tagging remains deliberately the maintainer's call (T-151).
- `packaging/package.ps1` tested for the dotnet binary with `Test-Path`, which answers "is there a file at
  this path" — false for a bare `dotnet` resolved from `PATH`, which is how it is normally invoked. It now
  asks `Get-Command`, which answers the question actually being asked.
- The build is back to **zero warnings** (it had drifted to 5): two unreachable-null warnings in the ffmpeg
  integration tests, a test declared `async` with nothing to await, and a `#pragma` placed one line too
  low to cover the events it was suppressing.
- …and it had drifted again, this time out of sight: an ordinary rebuild showed no warnings, but a full one
  (`--no-incremental`) showed six, all the same analyzer complaint about tests that block on a frame grab. An
  incremental build skips the projects that have not changed and does not repeat their warnings, so the six
  only appeared when that test project was recompiled. Four of the waits are now awaited. The other two are
  kept blocking by design — those tests drive their message pump by hand, one step at a time on one thread —
  and each says so in a suppression that covers that one line. Each of the six waits still fails its test
  when the grab it waits for never finishes, checked by making the fake grab hang (T-221).
- Two guards for bugs that hide behind a green suite. **Every screen that can take a disposer is now
  checked to actually receive one** from the app's composition root — the Delete-original feature once
  shipped completely inert because that one argument was missing, with every unit test passing, and only
  Split was guarded against a repeat. The new check discovers the screens by reflection rather than
  naming them, so a third one is covered the day it is written. **And the invariant totals in the
  spec index can no longer disagree with the specs**: the table's TOTAL row and the plain-English count
  above it are both compared against the per-spec rows, which are recounted from the spec files. Those
  two figures once sat 28 apart for two days with the suite green, because nothing compared them.

## [1.2.0] - 2026-09-02

_Prepared, never published: these changes first ship in 1.3.0._

A **minor**, not a patch: this run added features (profile backup/restore, delete-originals, snapshot
thumbnails, batch-wide apply) alongside the fixes.

### Added
- **Cut profiles — back up and restore** (G-051): a **Back up…** / **Restore…** pair in the profile bar
  writes every profile, pictures included, to one file you can keep, move to another PC, or share.
  Uninstalling never removed your profiles, but that only ever covered *this* machine; a file covers a new
  PC and a wiped disk too. Restoring is additive — profiles you already have are kept unless you say
  otherwise, and a damaged backup changes nothing at all.
- **Bulk Cut — Delete originals** (G-050): once a batch finishes, reclaim the space it left behind. The
  button names how many files and roughly how much space, sends them to the Recycle Bin (never a
  permanent delete), and skips anything that failed or whose trimmed file is missing. If a file cannot be
  removed it now says **what is holding it** — "Still in use: ep12.mp4 (held by ffmpeg.exe)" — instead of
  leaving you to guess.
- **Bulk Cut — auto-delete after a successful batch**, with an optional **empty the Recycle Bin**: for
  when the disk fills mid-session and reclaiming space by hand after every batch is a chore. Both are off
  by default. A batch where any row failed never deletes anything, and the two together are permanent
  deletion, so arming that combination asks you once and the footer says so in red before you press Run.
- **Cut profiles — use the frame you are looking at** (G-047): a **Use current frame** button makes the
  frame showing in the preview the profile's picture, instead of hunting for an image file.
- **Bulk Cut — one gesture sets the whole batch** (G-046): "Set intro/outro here" now applies across every
  ticked row rather than the selected one, so a season of episodes takes one action.
- **Bulk Cut — Run says what it will do first** (G-046): the count beside Run explains which rows are
  included and which are being skipped, before you press it. A user set one cut, pressed Run, got one
  file, and had to ask why.
- **The app reopens the way you left it** (G-049): the last-used tab is remembered across restarts, as the
  layout orientation already was.
- **Exact cut can replace originals safely**: the exact-cut path is now cleared for the replace-originals
  output mode, and is verified against real media rather than fakes.

### Fixed
- **Dropped files no longer vanish without explanation**: dragging a video the app did not recognise, or
  one already in the list, simply did nothing — indistinguishable from a broken drop target. The
  recognised-format list grew from 11 to 25 (adding **`.m2ts`/`.mts`** for camcorder and Blu-ray footage
  and **`.3gp`** for phone video, among others), and anything still not added is now reported: *"3 files
  were not added: 2 are not video files, 1 is already in the list"*.
- **Deleting originals no longer interrupts you**: Windows raised a "file in use" dialog on every run,
  even though the deletion then succeeded. It now reports refusals itself, in the app, and names the
  program holding the file.
- **Videos on a network share** (G-045): a share whose name contains a space (`\Seagate NAS\…`) failed
  to open with *"Invalid URI: The hostname could not be parsed"*. Such paths now play, and any path the
  preview genuinely cannot open explains itself instead of leaking a .NET error.
- **Saving a cut profile no longer breaks the screen**: saving the first profile made the header taller,
  and the layout let it swallow the rest of the tab until something forced a redraw. The content area now
  keeps its space however tall the header gets.
- **The save dialog no longer edits the wrong profile**: its thumbnail controls acted on the
  *previously selected* profile, so Clear there silently destroyed a different profile's picture. All
  picture editing lives in the profile bar now, where the selected profile is the one being acted on.
- **A profile's picture is optional and changeable**: it can be set from a frame, uploaded, or removed at
  any time after the profile is saved.
- **The profile bar no longer hides its own buttons**: the bar wraps instead of clipping when it runs out
  of width.
- **Delete originals no longer skips the video you were watching**: the preview held that file open, so
  the sweep refused exactly it and quietly removed one fewer file than it said. The app now releases its
  own handle first.
- **Delete originals is styled and placed as the destructive action it is**: it uses the screen's danger
  styling and sits at the opposite end of the footer from Run — it had been appearing on the pixels Run
  occupied a moment earlier, under the cursor of someone who had just been pressing it.

### Internal
- The window header now shows the running version, so it is obvious which build you are looking at.
- The release gate can now fail: 43 integration tests had been reporting *passed* on CI without executing,
  because the ffmpeg they need was looked for at one hardcoded path and fetched only after the tests ran.
- Running the test suite no longer overwrites your real application settings.
- A ~40%-per-run flake in the test suite was diagnosed and fixed (a wall-clock wait, not a race).

## [1.1.0] - 2026-08-29

### Added
- **Bulk Cut — Select all / Select none** (G-043): tick or untick every video in the list in one gesture,
  matching the Split screen. Ticked rows are the ones Run cuts — and the ones Apply to all writes to.
- **Bulk Cut — "Exact cut"** (G-042): cuts land exactly where you set them instead of snapping to the
  nearest keyframe. Only the fragment between the cut and the next keyframe is re-encoded (~1s); the
  remainder is still stream-copied. Lossless stays the default. A source whose codecs cannot be
  reproduced falls back to the lossless cut and reports why, rather than risking a bad file.
- **Bulk Cut — "Replace originals"** (G-041): opt-in output mode that writes each trimmed result over
  its original. Produce → verify → atomic replace, with the replaced original sent to the Recycle Bin;
  a counted confirmation is required and every failure path leaves the original untouched.

### Fixed
- **Bulk Cut — the snap is now visible** (G-041): rows show the requested time plus where it landed
  (`00:05.0 → 00:04.0 (−1.0s)`). Previously a cut that snapped to the same keyframe as the previous one
  changed nothing on screen, making a correct snap indistinguishable from an ignored click.
- **Bulk Cut — the cut-time field no longer overwrites your request** (G-041): clicking away from the
  IN/OUT field used to commit the displayed (snapped, 0.1s-truncated) value back over the time you set,
  and send that truncated value to the engine. Only a genuine edit commits now.
- **Bulk Cut — ticking a row now works** (G-043): the row checkbox and the app's own eligibility check
  shared one property, so every freshly imported row read as unticked while the underlying intent was
  already set. Clicking did nothing; clicking twice silently dropped the video from the batch — it stayed
  excluded even after you set a cut on it, and "Apply to all" skipped it. Intent and eligibility are now
  separate: a ticked row stays ticked, and a row the app is excluding says why ("nothing to trim yet —
  set an intro or outro") and dims instead of looking identical to a row that will run.
- **Bulk Cut — Exact cut no longer excludes rows it can cut** (G-043): eligibility was measured against
  the keyframe-snapped time while Exact mode cuts at the time you set. On a coarse keyframe grid a short
  intro snapped back to zero, so the row was excluded as "nothing to trim" for a trim Exact performs
  correctly.
- **Cut profiles — changing a thumbnail is reachable** (G-044): the upload existed but only inside the
  "Save current as…" popup, so re-picturing an existing profile was effectively impossible. There is now
  a **Thumbnail…** button in the profile bar, and a failed upload reports the problem instead of quietly
  doing nothing.
- **Cut profiles — a failed thumbnail upload no longer destroys the old one** (G-044): the previous
  picture was deleted before the new one was copied, so a copy that failed part-way left the profile
  with no image at all.
- **Bulk Cut — the coarse-keyframe warning blind spot** (G-041): a file with a mean GOP of exactly 4.0s
  produced no warning. The advisory now also reports how far a cut actually moved.

## [1.0.0] - 2026-08-26

**First published release.** The app is feature-complete for its original vision: split, join, and
bulk-trim video **losslessly** (ffmpeg stream-copy, keyframe-snapped — no re-encode, no quality loss),
with a full in-app preview player and a themed desktop shell. 922 automated tests green; 98% of the
documented spec invariants are covered (`docs/product/specs/`).

> Sections below detail the preview-player era (G-002 → G-016). The scope added after that, shipped
> across G-017 → G-040, is summarised here:

### Added (G-017 → G-040)

- **Bulk Cut** (G-036–G-040) — a third tab that batch-trims many videos at once: drop a list, set an
  intro-end (and optional outro-start) per row, keep the middle, run the batch. Includes a mini preview
  player with jog controls, **reusable cut profiles** (saveable, with optional user-uploaded thumbnails),
  **frame thumbnails at each cut point**, layout-mode-aware panes, and apply-to-all (per row / by profile).
- **Audio waveform** above the timeline (G-033) — see speech vs silence to place cuts.
- **Vertical-monitor mode** (G-032) — flip the two-column layout to a stacked portrait layout.
- **Hover-thumbnail preview** on the scrub bar (G-030) — the frame at the hovered time.
- **Progress surfacing** (G-025, G-027) — Windows taskbar-button progress + ETA in the title, per-part
  split progress, and clear Running / Completed / Cancelled / Failed operation states.
- **Themed desktop shell** (G-017, G-018, G-019, G-023, G-027, G-029) — a token-driven dark + gold theme
  across every screen, a custom themed window frame with vector caption icons, themed scrollbars, and
  a matching typographic system.

### Changed

- Split output now defaults to the loaded file's folder and resets on every load (G-020); cut markers
  are ordered by time position rather than insertion order (G-026); the Split tool panel was reflowed
  (G-034, G-035); release builds self-bundle ffmpeg (G-024).

### Fixed

- Clicking the scrub bar seeks to the click point instead of page-stepping (G-028); the app no longer
  self-closes on split → clear → load-new, backed by a global crash safety net (G-031); jog buttons
  freeze the preview on the exact frame instead of playing a ~1s burst; Bulk row selection is instant
  (the heavy preview open is debounced, latest-wins).


Goal G-002: an **in-app video preview player** with **visual cut selection** on the Split screen,
then hardened over G-004→G-007 — the preview now decodes through **FFmpeg** (so it plays what the app
can cut, including HEVC / MKV / 4K), the black/white/scene **auto-detect feature was removed**, and
the player gained a full navigation-control surface plus a drag-resizable video pane. Still no
re-encode — the player only previews; every cut continues to keyframe-snap through the same path.

### Added

- **Bulk Cut tab — batch intro/outro trim (G-036, implements design D-004)** — a **third tab** batch-trims
  the **intro** (and an optional **outro**) off many videos at once, keeping the middle of each. Add videos
  (multi-select or drag-drop, deduped by path) into a scrollable list; on each row's **dual-handle scrub bar**
  mark the **gold intro-end** handle and an optional **blue outro-start** handle (the kept middle glows gold),
  or set one row and **"apply cut points to all"** — the **outro is measured from the end**, so same-series
  episodes of different lengths line up, and each target re-snaps + re-validates (rows the copy invalidates are
  **reported, not silently dropped**). Every cut is **stream-copy + keyframe-snapped**, exactly like Split.
  Output is `<name>_trimmed<ext>` **beside each source**; **originals are never touched**; a name collision
  **auto-suffixes** (`_trimmed_2`, `_3`, …) unless you tick **Overwrite**. The batch runs **sequentially and
  failure-isolated** (one bad row never aborts the rest; failed rows are offered for retry), with a per-row +
  aggregate progress surface on the taskbar/title, and **Cancel keeps finished files and rolls back only the
  in-flight one**. Architecturally this adds **no second ffmpeg path** — a bulk trim IS a Split that keeps one
  middle segment: rows funnel through the existing `ISplitEngine.SplitAsync` per-segment `-c copy` path
  (kept-index resolved by `KeptSegmentSelector`), orchestrated by a new UI-free Core `BulkTrimEngine`
  (sequential batch loop, collision policy, disk pre-flight, ledger) that the WPF-free `BulkCutViewModel` /
  `BulkItemViewModel` delegate to. See [ADR 0015](docs/architect/adr/0015-bulk-trim-reuses-split-single-segment.md).
- **Bulk Cut — preview player, jog controls, and reusable cut profiles (G-037)** — the Bulk Cut tab gains
  an **in-app preview player**: click a row and it plays in a **shared preview pane** at the top of the
  tab (one decoder for the whole list, **reusing the Split screen's player** — transport, scrub,
  hover-thumbnail, the **±1s / 5s / 10s / 20s / 1m / 5m / 10m / 20m** jog buttons, and frame-step), so you
  can find the exact frame and click **Set intro-end here** / **Set outro-start here** to drop that row's
  cut from the playhead (**keyframe-snapped**, same as every cut). A **draggable splitter** divides the
  pane from the list and the selected row carries a **gold ring**; only the active tab decodes (a tab
  switch or a batch run stops the preview). And **reusable cut profiles**: **Save current as…** names a
  row's cut (intro-from-start + optional outro-from-end) and **persists it to settings** (survives
  restart, upsert-by-name); pick one from the profiles bar and **Apply → selected** or **Apply → all** —
  the outro measured **from the end** so uneven-length episodes align, each target **re-snapped +
  re-validated**, and any row the profile invalidates **flagged red** with an aggregate "Applied to N ·
  M now invalid" note; **Delete** removes it. There is **no new player or ffmpeg path** — the pane reuses
  `PlayerView` and the set-at-playhead gestures re-snap through the existing cut path; the `CutProfile`
  model is a WPF-free Core record persisted by `IAppSettings`. See
  [ADR 0016](docs/architect/adr/0016-shared-bulk-preview-player-and-cut-profiles.md).
- **Bulk Cut — profile thumbnails + per-row cut-point frame previews (G-038)** — cut profiles now carry an
  **optional thumbnail**: **Save current as…** auto-captures the **frame at the row's intro-end** as the
  profile's default thumbnail, **Upload image…** overrides it with your own picture, and **Clear** removes it;
  the thumbnail shows **beside the profile's name in the picker** and **persists across restarts** (deleting a
  profile removes its thumbnail too). And each row now shows small **frame thumbnails at its cut points** — the
  **intro-end** (gold ring) and, when an outro is set, the **outro-start** (blue ring) — so you can verify a cut
  by eye; they **update as you drag** the handles. Both are **best-effort** — a frame that can't be captured just
  shows a placeholder and never blocks a save or a batch. There is **no new ffmpeg/frame path**: cut-point frames
  reuse the same `IThumbnailService` the hover-preview uses (debounced + latest-wins, behind a **dedicated
  concurrency gate** so they never starve the keyframe scans), and profile thumbnails are copied into a per-user
  `profile-thumbs` folder by a new `ProfileThumbnailStore`. The stored value is a **path only, never image
  bytes**, and the `settings.json` round-trip is **backward-compatible** (an older file with no `thumbnailPath`
  loads cleanly).
- **Split tool-panel 50/50 layout (G-035, implements design D-003)** — the Split screen's tool panel is now a
  **bounded 50/50 star-row layout**: the **Cut markers** list and the **Parts to export** list each take ~half of
  the panel's height and grow with the window, and each scrolls internally when it overflows its half. "Add cut at
  playhead" now shares **one wrapping row** with the POSITION time field + "Add at time" (both add gestures on a
  single line that wraps gracefully when narrow), and **Parts to export is full-width** below the markers. The Run
  button stays reachable on short windows (the lists' internal scroll absorbs overflow), and the split is
  axis-agnostic so it works in both horizontal and vertical (D-001) modes.
- **Audio waveform above the timeline (G-033, implements design D-002)** — the Split screen now shows the
  loaded video's **audio waveform** as a band above the timeline, aligned to the same time axis, so you can
  *see* speech vs silence and place cut points on natural boundaries. It's **vector-drawn + themed**, and
  **fused with the mark bar** — the playhead line and cut-marker ticks run continuously through both the wave
  and the timeline, and **clicking the wave seeks**. Peaks are extracted in the background on load (a new Core
  `IWaveformService` — ffmpeg → downsampled mono PCM → normalized peak array, LRU-cached, best-effort) and never
  block the load; a **silent / no-audio** video hides the band. Stacks with vertical mode.
- **Vertical-monitor mode (G-032, implements design D-001)** — a **toggle button in the title bar** flips the
  whole app between the horizontal two-column layout and a **vertical stacked layout** for portrait monitors:
  video + timeline on top (full width), the tool panel stacked below (scrollable), with the divider rotated to a
  horizontal splitter. One toggle flips **both Split and Join**; the chosen **`LayoutMode` persists** across launches
  (`settings.json`), and the horizontal and vertical splitter positions are remembered **independently per axis**.
  Built as a reusable `OrientedSplitPanel` (one instance of each region, column↔row flip driven by `IsVertical`) so
  every existing control/binding — and the hover thumbnail + scrub click — is unchanged.
- **Scrub-bar hover thumbnail — hovering the timeline shows a frame preview at that time (G-030).**
  Hovering the player scrub bar shows a small frame image at the hovered time, following the cursor with
  an `mm:ss` label, so you can find a split point by sight without moving the main player. Frames come
  from a separate ffmpeg CLI process (bucket-cached temp jpgs, kept apart from the FFME preview); hover
  is debounced + coalesced latest-wins so a fast sweep stays smooth, best-effort (a failed grab shows
  nothing, never blocks), and the temp cache is swept on new load / clear.
- **Per-part split progress (G-025)** — splitting into N parts now shows each part's row in "Parts to
  export" advancing **Pending → Writing (live %) → Done (✓)** as it's written, not just one overall bar.
  A dedicated `IProgress<PartProgress>` channel drives it: the per-segment subset path reports its part
  index naturally, and the **fast single-pass segment-muxer path is preserved** — the current part is
  *derived* from ffmpeg's reported time via a pure, unit-tested `PartAt(time, boundaries)` mapping (no
  extra ffmpeg passes). The active row shows a gold live-fill; completed rows a green ✓.
- **Windows taskbar-button progress + ETA in the title (G-025)** — a running split/join shows a live
  progress fill on the **Windows taskbar button** (green while running, indeterminate pulse while
  preparing, red on failure, clearing cleanly when done), via `TaskbarItemInfo` bound to the active
  screen's operation. Because the taskbar button can't render text, the **ETA + %** ride in the window
  **title** (`"Splitting 45% · ~1m 20s — Video Split / Join"`, visible on taskbar hover / alt-tab); the
  in-app caption keeps showing the app name.
- **Clear operation states — done / cancelled are no longer invisible (G-027)** — the progress UI used
  to vanish silently on completion. Now the operation lifecycle has four distinct surfaces: **Running**
  (gold bar + status + ETA + Cancel), **Completed** (green ✓ + a result line — "Split into 3 parts" /
  "Joined 4 clips → joined.mkv" — plus **Open folder**), **Cancelled** (a muted note, not red), and
  **Failed** (the red error block with Copy error / Open log). Exactly one shows at a time and it resets
  on the next run / load / Clear (no stale "done"). On both Split and Join.
- **Themed scrollbars (G-027)** — scrollbars now use a thin dark-and-gold style consistent with the
  IBM Plex design (track on a low surface tier, a rounded `BorderStrong` thumb that turns **gold on
  hover/drag**), applied app-wide via an implicit `ScrollBar` style — replacing the default light
  Windows scrollbar chrome.
- **Cut markers list is ordered by time position, not the order added.** When you place cuts out of
  chronological order (a cut at 5:00, then one at 2:00), the "Cut markers" list now reads top-to-bottom
  in time order (2:00 above 5:00) instead of add order. A marker placed while the keyframe scan is still
  running settles into its correct time slot once its snap resolves, and removing a marker keeps the rest
  ordered. The split output was already time-ordered (the plan and the "Parts to export" segments sort by
  time) — this is a marker-list display fix only.
- **Two-column layout matching the design sample (G-019)** — both screens now split into a **left
  visual column** (the preview player + timeline/scrubber) and a **right tool panel** (Load / Clear
  and everything below — file-info, cut markers, parts-to-export, output, Run) behind a **draggable
  column splitter** (right panel 360px default, 300–520 range). The app adopts the sample's identity:
  **IBM Plex Mono / Sans** bundled (OFL-1.1, in `src/App/Fonts/`), the full dark surface + gold +
  semantic palette, and tight 6–12px radii. New sample structure — an app header with the
  "lossless · no re-encode" tagline, a gold **format badge** (`HEVC · MATROSKA`), a Split **file-info
  card** (`container · duration · size`), **"Cut markers"** and **"Parts to export"** section headers,
  mono **DIR / NAME** output fields, and a Join **"Estimated result"** panel (total duration + approx
  size). Pure formatting/estimate helpers extracted to `Core/Media/MediaFormat.cs` (fully unit-tested);
  all existing bindings/commands preserved — a relayout + restyle, not a rewire.
- **Output folder defaults to the loaded file's folder (G-020)** — the split output directory now
  **defaults to wherever the loaded file lives** and **re-anchors on every new load** (drag or picker),
  so exports land next to the source by default. It stays fully editable for the one-off case; a manual
  change is discarded the next time you load a file. The file-picker's remembered *input* folder is
  unchanged.
- **Selectable split parts (G-015)** — after you set cut points, the Split screen lists the resulting
  parts as a checklist (`Part 2 · 05:00–10:00 · 5:00`) with **All / None** toggles, and **only the
  parts you check are written** (`SplitSegmentViewModel` + `SplitRequest.SelectedSegmentIndices`).
  Unselected parts cost no time or disk — a strict subset extracts via a per-segment `-ss/-to -c copy`
  path (one ffmpeg run per chosen part), while a full selection keeps the fast single-pass segment-muxer
  path. Still lossless, and each selected part keeps its **original** part index in the filename (a
  chosen middle part stays `…_part02`). The Run button reflects the selection ("Split 2 of 3 parts").
- **Clear / Clear all (G-014)** — a **Clear** button on the Split screen unloads the current video and
  resets the whole screen (blank preview via `IMediaPlayer.Unload()`, markers / timeline / output /
  results cleared, the background keyframe index cancelled); a **Clear all** button on the Join screen
  empties the clip list and resets the compatibility verdict. Both are disabled while an operation is
  running so you can't wipe the workspace mid-op.
- **Staged operation status (G-013)** — a running split/join shows the current **stage** synced to the
  real work rather than a timer (`OperationStatus` reported through an `IProgress<OperationStatus>`):
  split runs **Preparing → Splitting (N parts) → Finalizing → Done**; join runs **Checking
  compatibility → Joining → Finalizing → Done**.
- **Estimated time remaining (G-013)** — while a split/join runs, a friendly ETA shows beside the
  status ("~1m 20s left", or "estimating…" until there's enough signal). It's smoothed (EMA over
  elapsed-vs-progress in `EtaEstimator`) so it trends down without lurching on ffmpeg's bursty
  `time=` reports, and it clears when the run ends.
- **In-app preview player** on the Split screen — the loaded file plays right there with
  play / pause / stop and a scrubbable timeline slider, and a `mm:ss.f / mm:ss.f` position/duration
  readout. Built behind an `IMediaPlayer` abstraction (`FfmeMediaPlayer` in production;
  `NullMediaPlayer` no-op default) with a WPF-free `PlayerViewModel`.
- **FFmpeg-decoded preview (G-004)** — the preview now decodes via **FFME/FFmpeg**
  (`src/App/Media/FfmeMediaPlayer.cs`, package `FFME.Windows`, behind the unchanged `IMediaPlayer`
  seam), **replacing the WPF `MediaElement`**. Because it decodes through the same bundled FFmpeg as
  the split/join engine, it plays formats Windows Media Foundation could not — **HEVC, MKV, 4K, and
  other exotic container/codec combos** — so the "preview unavailable" banner is now rare.
  `App.OnStartup` sets `Unosquare.FFME.Library.FFmpegDirectory` before any FFME control loads. **One
  bundled ffmpeg *shared* build** (`ffmpeg/` folder) now serves **both** the preview (shared DLLs)
  and the engine (`ffmpeg.exe` / `ffprobe.exe`); dev setup fetches it via
  `packaging/fetch-ffmpeg-shared.ps1`, packaging bundles it, and `THIRD-PARTY-NOTICES.md` covers FFME
  + the GPL ffmpeg build.
- **Player controls to find the exact split point (G-007)** — skip buttons (**±1s / ±5s / ±10s /
  ±20s / ±1m / ±5m / ±10m / ±20m**), **frame-step** (±1 frame), **jump to start / end**, plus a
  **volume slider + mute** and a **playback-speed** selector (**0.25×–2×**), all on `PlayerViewModel`
  / `PlayerView`.
- **±10m / ±20m skip buttons (G-011)** — the player's jog row gained back/forward **10-minute** and
  **20-minute** skips alongside the existing 1s/5s/10s/20s/1m/5m jumps, so long clips can be traversed
  in far fewer clicks (`PlayerView.xaml`, routed through the same `SkipCommand`).
- **Copyable error + saved full log (G-010)** — a failed split/join now shows a **selectable** error
  with a **Copy error** button (copies the headline + hint + full detail + log path) and an **Open
  log file** button that reveals the saved log in Explorer. The complete ffmpeg output — command,
  exit code, UTC timestamp, and full stderr — is written to
  `%LOCALAPPDATA%/VideoSplitJoiner/logs/<op>-<timestamp>.log` (`ErrorLogWriter`), and `UserFacingError`
  gained `LogFilePath` / `FullText` to carry it. The preview-unavailable banner is likewise selectable
  with its own Copy button.
- **Remembered last folders (G-010)** — the app now remembers your **last input and output folders**
  across runs. They persist to `%APPDATA%/VideoSplitJoiner/settings.json` (`AppSettings`); the file
  picker opens at the last input folder and the output directory defaults to the last-used one.
- **Resizable video pane (G-006)** — the Split screen's preview area is drag-resizable via a
  `GridSplitter` in `SplitView.xaml`.
- **Set cut point at playhead** — park the player and drop a cut marker at the current position.
- **Visual timeline strip** under the player showing the **playhead** and a tick per **cut marker**.
  **Click the strip** to drop a cut at that position; **click a marker tick** to seek to its snapped
  cut. Built from pure `TimelineMath` (normalized ↔ time) + a `TimelineViewModel` projection.
- Every visually placed cut (playhead-capture or timeline-click) funnels through the existing
  `AddCutAt` → **keyframe-snap + dedupe** path — one snap implementation, no new cut logic.
- **Drag and drop** — drag video files from Explorer onto the **Split** screen to load the first file
  (via the existing `SplitViewModel.LoadCommand`) or onto the **Join** screen to add them all in drop
  order (via `JoinViewModel.AddFilesCommand`, compat re-check follows), plus **drag-to-reorder** the
  Join clip list (same `MoveAsync` path as the Up/Down buttons). Drop plumbing is thin code-behind
  over the existing VM commands; the accept-filter is a pure, tested `VideoFileFilter` helper. An
  internal reorder drag is distinguished from an external file drop by its clipboard payload type
  (`JoinItemViewModel` = reorder, `FileDrop` = add). Non-video files are ignored.

### Changed

- **Bulk Cut — layout-mode-aware, refreshed profiles UI, and apply-to-all reliability fix (G-039)** — the
  Bulk Cut tab now **follows the vertical/horizontal layout toggle**: its preview pane and row list are
  wrapped in the same `OrientedSplitPanel` the Split screen uses, so **vertical mode stacks** the preview
  above the list and **horizontal mode places them side-by-side**, with a themed splitter draggable in
  both orientations and a **Bulk-specific remembered split position per axis** (kept separate from the
  Split tab's, and backward-compatible in `settings.json` — an older file with no bulk keys just falls
  back to the Bulk defaults). The **profiles area is regrouped** from a flat inline strip into a bordered
  **"Profiles" card** — a thumbnail-aware picker, a gold primary **Save current as…**, a paired
  **Apply → selected / → all** split-control, and a muted **Delete** — a tokens-only restyle with the
  same commands, thumbnail display, and gating (no behavior change). And **apply-to-all now re-fires
  reliably every time**: the per-row *apply cut points to all* and the profile *Apply → all* buttons
  used to go stale after their first use; they now re-enable deterministically on every change (an
  app-wide `RelayCommand` notification fix) and each re-apply re-reads the **current** source. See
  [ADR 0016](docs/architect/adr/0016-shared-bulk-preview-player-and-cut-profiles.md).
- **Custom themed window frame (G-018)** — the default light Windows title bar is replaced by a custom
  **dark title bar** (WindowChrome) matching the theme: the app title with a gold accent on the left,
  and themed minimize / maximize-restore / close caption buttons (close hovers red) on the right. The
  window still drags, resizes on all edges, and maximizes/restores correctly without covering the
  taskbar (a `WM_GETMINMAXINFO` work-area clamp + maximized content margin).
- **New premium dark + gold theme (G-017)** — the whole app is restyled to a token-driven **dark theme
  with a gold accent** (`#e0a83a`): near-black window (`#0d0f13`), charcoal rounded panels (`#15181e`),
  pure-black video area, and gold used consistently for primary actions (Run, play), the timeline
  **playhead and cut pins**, focus, and selection. Built as a design-token system — `src/App/Themes/`
  `Tokens.xaml` (brushes, corner radii, typography) + `Controls.xaml` (themed control templates), merged
  in `App.xaml`; every view references tokens, no hardcoded colors. Text uses theme tokens (readable on
  dark); compat green/red and error affordances are preserved, dark-tuned.
- **Split/join always show visible progress (G-012)** — a running operation now always shows a progress
  bar plus a status label, never a silent window. When granular progress hasn't arrived yet the bar
  animates as an **indeterminate busy indicator** (`OperationViewModel.IsIndeterminate`) instead of
  sitting frozen at 0% — the cure for the "-c copy split looks stuck" problem, since ffmpeg's `time=`
  can be sparse. It flips to a determinate bar the instant a real fraction arrives.
- **Faster, non-blocking video load (G-008)** — loading a file on the Split screen no longer waits on
  the full keyframe scan. `SplitViewModel.LoadAsync` now gates only on the fast metadata probe: it
  shows the file info and **opens the preview immediately**, then indexes keyframes in a
  **cancellable background task**. A new `IsIndexingKeyframes` flag (with `KeyframesReady`) drives a
  non-blocking **"indexing…"** hint; a new load cancels the previous file's index (stale-guard), and a
  cut placed while indexing awaits the same in-flight scan so it still snaps correctly (never to an
  empty list). Separately, `MediaProbe.GetKeyframesAsync` now scans keyframes at the **demux (packet)
  layer** (`-show_packets`, keeping `K`-flag packets) instead of decoding frames (**~3.86× faster**;
  4K: 216ms→56ms), with the previous `-skip_frame nokey` frame scan kept as a **fallback** when the
  packet query is empty or throws. Same sorted-distinct keyframes, per-file cache, snapping, and GOP
  behavior.
- **4K preview performance (G-005)** — the FFME preview now uses **hardware-accelerated decoding**
  (D3D11VA / DXVA2 / …) plus a **downscaled preview surface** (`src/App/Media/PreviewScale.cs`, capped
  at ~1080p, aspect-preserving, even dimensions) so large 4K sources play back smoothly without
  saturating the WPF UI thread. The **cut is unaffected** — it stays `-c copy` and is never decoded,
  so it always runs at the source's full resolution.

### Removed

- **Auto-detect (G-005)** — the black/white/scene **auto-detect** feature has been **removed**: no
  more `Core/Detect` layer, `SplitPointDetector`, detect passes, or candidate UI (candidate ticks /
  ranked candidate list). Manual cut markers, playhead-capture, and timeline-click cuts remain the
  ways to place cuts.

### Fixed

- **Bulk Cut — instant row selection (debounced preview) + apply-to-all now reachable/labelled in both
  layout modes (G-040)** — selecting a row in the Bulk Cut list is now **instant**: the row highlights and
  its controls light up immediately, while the heavy preview open is **deferred behind a short (~250ms)
  latest-wins debounce**, so **arrowing or scrolling through the list opens only the row you settle on**
  instead of firing one FFME decoder init per row swept past (the old selection lag / "doesn't work").
  Clearing the selection or starting a batch run **cancels a still-pending open**, so a stale preview never
  lands after the list is cleared or the run has begun; the settled open still goes through the last-line
  `MediaReopenGuard`. Separately, the per-row **apply-to-all** (⧉) had been **clipped off the right edge and
  unreachable in horizontal (narrow-list) mode** once the cut-point thumbnails + IN/OUT readouts overflowed
  the row — it and the **remove** (✕) button now sit in a **right-docked action cluster that stays reachable
  in both layout modes**, relabelled per-row **⧉ "all"** (with a tooltip) and, in the Profiles card,
  **⧉ Apply to selected / ⧉ Apply to all**. The debounce is a WPF-free view-model change and the
  discoverability fix is view/label/layout only — **same commands, same apply semantics**, no behavior change.
- **Cut markers appear instantly (G-012)** — placing a cut (Set-cut-at-playhead, manual add, or a
  timeline click) now drops the marker **immediately**, even while the background keyframe index is
  still running, instead of waiting for the scan. The optimistic marker shows a **"snapping…"** hint
  (`CutMarkerViewModel.IsSnapPending`) and resolves in place to its nearest keyframe once the index
  arrives (re-deduping on the final snapped time). When keyframes are already present the cut still
  snaps synchronously as before.
- **Per-segment cut end boundary (G-015)** — the subset export path extracts each selected part with an
  explicit `-to == snapped end`, while the plan's final part omits `-to` to run to end of file — so a
  selected middle part gets the same boundary the segment muxer would have produced.
- **Non-ASCII / unicode paths (G-010)** — files with non-ASCII paths (e.g. Japanese characters) now
  work end-to-end. Both `FfmpegRunner` and `FfprobeRunner` decode the child process' stdout/stderr as
  **UTF-8** (`StandardOutputEncoding` / `StandardErrorEncoding = UTF8`) regardless of the Windows
  console codepage, so unicode paths in the ffprobe JSON and in error output survive intact instead of
  becoming mojibake, and error text shows the real characters.
- **`.ts` / mpegts split failure (G-010)** — splitting an `.ts` (mpegts) file (which previously failed
  with exit `-28`) now works. The failure was the mangled-path symptom of the encoding issue above and
  is resolved by the UTF-8 fix. Relatedly, an out-of-space write (exit `-28` / `ENOSPC`) is now mapped
  to a clear **"not enough space to write the output"** (DiskFull) error — instead of surfacing an
  unrelated benign mpegts warning as the headline — and `SplitEngine` runs a best-effort **pre-flight
  free-space check** so an obviously-too-small output drive fails early with that friendly message.
- **Scrub pop-back (G-009)** — dragging the scrub slider (or using skip / frame-step / jump) now
  lands the playhead **at the position you chose and holds it there**, paused or playing. Previously a
  stale `PositionChanged` echo arriving during FFME's async seek (or ongoing playback) would yank the
  slider back to where playback actually was. `PlayerViewModel` now arms a **seek-target hold** on
  every user seek and ignores off-target echoes until the seek settles — cleared deterministically by a
  new `IMediaPlayer.Seeked` completion event, with a ~250ms tolerance and a bounded-tick anti-freeze
  backstop so the slider can never get stuck. The scrub slider also suppresses echoes while the thumb
  is being dragged (seek on release).
- **Responsive scrub (G-016)** — the video now follows the pin **live while you drag** it, instead of
  staying frozen until release. Seeks are **coalesced** (only one seek is in flight at a time; while it
  runs, only the *latest* pin position is kept and issued on completion — stale intermediate positions
  are dropped) and **throttled** (~70ms), so a fast drag converges to where the pin is now with no
  backlog/lag. Routes through the same seek-target hold, so the pop-back protection above still holds.

### Notes

- The preview decodes through **FFmpeg** (via FFME) — the same bundled build the engine uses — so it
  plays what the app can cut. A file the player still cannot open shows a **"Preview unavailable —
  you can still cut this file"** banner and remains fully cuttable — preview failure is not a load
  failure.

## [0.1.0] - 2026-07-15

First end-to-end release (goal G-001): a working Windows split/join app with a bundled FFmpeg and
a packaged distributable. Every operation is lossless stream-copy (`-c copy`) — no re-encode.

### Added

- **Split screen** — load a video, place cut markers manually or via auto-detect, and extract
  contiguous segments in a single stream-copy pass via FFmpeg's segment muxer. Cuts snap to the
  nearest keyframe; each segment reports its actual snapped boundary and signed delta. Coarse-GOP
  files raise a warning that cuts may move noticeably. Configurable output directory and segment
  naming pattern; overwrite protection.
- **Auto-detect split points** — three decode-only passes (black via `blackdetect`, white via
  `negate,blackdetect`, hard scene cuts via `select=gt(scene),metadata=print`), merged and returned
  as keyframe-snapped, ranked candidates. Never writes a file, never re-encodes.
- **Join screen** — gather and reorder clips, with a live compatibility verdict. A compat pre-flight
  compares codec, resolution, pixel format, time base, and audio layout against the first clip;
  incompatible sets are **refused with a named reason and no output written**. Compatible clips are
  joined via the stream-copy concat demuxer.
- **UI-free Core library** — `MediaProbe` (duration/streams/codecs, cached keyframe index,
  nearest-keyframe snapping, average GOP), `SplitEngine`, `JoinEngine` + `CompatChecker`,
  `SplitPointDetector`.
- **Single FFmpeg choke-point** — `FfmpegRunner` / `FfprobeRunner` (all execution flows through here;
  kill-tree cancel; never throws on non-zero exit), `FfmpegBinaryLocator` (explicit override →
  app-local `ffmpeg/` folder → PATH), and a typed `ArgumentList`-based `FfmpegArgs` builder.
- **No-re-encode invariant** enforced structurally, at runtime, and by tests for both split and join;
  detection enforced decode-only the same way.
- **Friendly errors** — `FfmpegErrorMapper` categorizes raw FFmpeg stderr into user-facing messages
  with hints, always preserving the raw output for a details expander. Shared progress / cancel /
  error handling via `OperationViewModel`.
- **Packaging** — `packaging/package.ps1` produces a single-file, self-contained win-x64 publish,
  bundles `ffmpeg.exe` / `ffprobe.exe` into an app-local `ffmpeg/` folder, includes license notices,
  and zips a versioned distributable. `THIRD-PARTY-NOTICES.md` documents FFmpeg attribution and flags
  that the bundled gyan.dev "essentials" build is GPL (swap to an LGPL build before public release).

### Known limitations

- Cuts are keyframe-accurate, not frame-exact — the deliberate trade-off for zero re-encode.
- Join refuses incompatible clip sets rather than re-encoding to reconcile them (no re-encode in v1).

[0.2.0]: https://keepachangelog.com/
[0.1.0]: https://keepachangelog.com/
