TargetCalibrator
================
Shows a small dot in the headset, moves it through a grid of known directions, and records where the
PSVR2 eye tracker says you are looking at each one. Prints an error table at the end.

Run (SteamVR must be running first):
    cd to this folder, then:   dotnet run

Useful options (after "dotnet run --"):
    --pre 20          seconds of setup before the first dot (default 30)
    --dwell 3         seconds per target (default 3)
    --passes 2        go through the grid twice (second pass runs bottom to top)
    --yaws 25,0,-25   yaw of the grid columns, degrees, + = left
    --pitches 20,10,0,-10,-20   pitch of the grid rows, degrees, + = up
    --dist 3          distance of the dot from your head, metres
    --nospeech        turn the spoken instructions off
    --check           save nothing; compare the SAVED calibration against this run (use for a second run)
    --nosave          run and fit, but do not write the calibration file
Example:  dotnet run -- --pre 15 --passes 2

Reading mode (dotnet run -- --read)
    A paragraph appears on the same head-locked layer as the dots. Read it line by line: a word is struck out
    once your eyes have rested on it and then moved away. A gaze dot shows the corrected gaze.
    The view has 16 control points (4 rows x 4 columns); the paragraph is placed over the selected point.
        Left stick   choose the point (one flick = one step)
        Right stick  nudge that point (push the way the dot should move)
        Square       dot on / off
        Triangle     next passage (five built in; also moves on by itself when all words are read)
        Circle       learning on / off (the mode also adjusts zones slowly from where you rest on words; vertical only is reliable)
    The first time, a short guided setup asks you to push each stick and press Square and learns the mapping
    (saved to Documents\PSVR2GazeInput.json; --rebind redoes it). Nudges are saved automatically into
    Documents\PSVR2GazeCalibration.json. A status strip at the top of the panel shows the selected zone, its live nudge values and a small
    4 x 4 map (selected cell filled, adjusted cells shaded).
    Keyboard fallback: arrows, I/J/K/L, G, Esc (console window focused).
    Options: --pre --dist --width --em --dot --dwell --learnv --learnh --nolearn --textfile --rebind --nospeech  (see ReadMode.cs).
    Every fixation is logged to reading_log_<time>.csv. The first run asks you to press Triangle and Circle once.

Alignment mode (dotnet run -- --align)
    Random targets (default 48) appear one at a time inside the area your eyes can reach (default +/-36 deg sideways,
    31 up, 27 down; set from the --fov result), at least 5.5 deg apart, with the shape changing (dot, bullseye).
    A hollow gaze ring is always visible and follows the corrected gaze. It shrinks while you hold steady (like an
    archery reticle) and springs open when you move. When it has closed, the correction is moved so the ring lands on the
    target. Then trim: arrow keys 0.1 deg (Shift 0.5, Ctrl 0.02). Space = accept and next (only once measured), S = skip,
    R = measure again, Backspace = back, T = change shape, Esc = stop early.
    At the end all accepted points are fitted together into the 16 zone nudges; it prints the error with the old
    calibration, with the new fit, and with the new fit on points left out (the honest number), then asks y to save.
    Options: --points --yawreach --up --down --minsep --grid --pre --dist --target --ringmax --ringmin --hold --radius
    --auto --autosave --nosave --nospeech --nobeep.   --grid uses the 16 zone points instead of random ones.
    Log: align_log_<time>.csv. A backup of the calibration file is made before saving.

Pursuit mode (dotnet run -- --pursuit)
    A dot drifts slowly over the whole field for about 108 s; just follow it. Afterwards all 16 zones are fitted at once
    (the delay of your eyes behind the dot is estimated and allowed for). It prints the error before/after and asks
    whether to save (y). Options: --pre --dist --dot --duration --nosave --nospeech. Log: pursuit_log_<time>.csv.

Field-of-view mode (dotnet run -- --fov)
    The whole view turns grey. Look at the middle, then slowly trace the very edge of what you can see, around, 2-3 times.
    It reports how far out the corrected gaze reached in each direction, where each of the 16 zone points sits relative
    to that edge, and the headset-reported field of view. Output: fov_samples_<time>.csv and fov_map_<time>.svg (open in a browser).
    Options: --pre --seconds --dist --span --showdot --nospeech.

Automatic calibration (dotnet run -- --watch)
    Stays running while SteamVR is up (only on a PS VR2). The FIRST time the headset is worn after it starts (SteamVR's
    initial start) it waits 15 s and runs the FULL calibration: 48 random targets over the reachable gaze area, shrinking
    ring, each accepted automatically when the ring closes. The straight line and all 16 zone nudges are fitted from that
    run's data only. EVERY LATER time the headset is taken off and put on again it waits 15 s and runs the SHORT test: one
    target at each of the 16 zone points; the straight-line offset and gain are refitted and saved (zone nudges from the
    full calibration are kept). A fit that does not look sane (error over 1.2 deg, odd offset or gain, too few points) is
    NOT saved. Beeps: two at the start, one per target, three rising when saved, one low when not saved.
    --now        run one FULL calibration immediately (no headset-on detection needed); add --short for the 16-dot test
    --install    register with SteamVR so it starts with SteamVR (run  dotnet build  first; run once)
    --uninstall  remove that registration
    Options: --wait --hold --points --fit --nosave --force --dist --target --ringmax --ringmin --radius.
    Every run adds a line to watch_runs.csv next to the calibration file. Backups are never deleted (one per saved run).
    It only runs on a PS VR2 (it checks the headset's tracking system name; --force skips the check).

Driver copy of the calibration (--export, --export-off)
    The PSVR2 toolkit driver (the edited build in the driver folder) corrects the gaze it gives to SteamVR using the
    plain-text file  %LOCALAPPDATA%\PSVR2GazeCalibration\correction.txt . Every calibration this program saves writes that
    file too, and the driver re-reads it about once a second, so a new calibration is live without restarting SteamVR.
    --export       write that file from the saved calibration (Documents\PSVR2GazeCalibration.json) and switch the correction ON
    --export-off   write it with the correction switched OFF (gaze passes through unchanged)
    The shared-memory stream that this program reads stays RAW, so calibrating never measures an already-corrected gaze.

Headset worn test (dotnet run -- --worn)
    Prints a line each time SteamVR reports the headset put on / taken off (activity level and events). Changes nothing.

Calibration file
    A normal run fits a straight-line correction per axis and saves it to
        Documents\PSVR2GazeCalibration.json
    (an older file is kept as PSVR2GazeCalibration_<time>_previous.json). Per axis:
        measured = offset_deg + gain * true      corrected = (measured - offset_deg) / gain
    yaw + = left, pitch + = up, degrees; yaw = atan2(x, z), pitch = asin(y) of the combined gaze direction.
    To test it: sit the same way, run   dotnet run -- --check   and read the before/after error table.

Files
    Program.cs        the run, logging and summary
    GazeApi.cs        reads gaze from PSVR2Toolkit's psvr2_toolkit_capi.dll
    DotOverlay.cs     the SteamVR overlay dot
    PanelOverlay.cs   the SteamVR overlay with the paragraph (text drawn with Windows GDI)
    GazeCorrection.cs straight-line fit + 4 x 4 smooth zone nudges
    ControllerInput.cs  thumbsticks and Square button, with guided setup
    ReadMode.cs       the reading mode
    AlignMode.cs      the target + shrinking ring mode
    PursuitMode.cs    the moving-dot mode
    WornMode.cs       the headset on/off test
    FovMode.cs        the grey-plane field-of-view mode
    WatchMode.cs      the auto-test when the headset is put on, and the SteamVR registration
    ModeCommon.cs     shared helpers (voice, beep, saving with backup)
    openvr_api.cs     Valve's OpenVR C# binding (SDK 2.18.4), unchanged
    openvr_api.dll    Valve's OpenVR client library (SDK 2.18.4), unchanged
    LICENSE-openvr.txt  Valve's licence for the two openvr_api files

Background running (--hidden)
    --install registers the program to start with SteamVR as  TargetCalibrator.exe --watch --hidden . In that mode the
    console window is hidden (it may flash for a moment at start) and everything it prints goes to
    %LOCALAPPDATA%\PSVR2GazeCalibration\watch.log  (renamed with a time stamp when it passes 2 MB; nothing is deleted).
    To see it live in a window instead, run it by hand without --hidden:  TargetCalibrator.exe --watch
