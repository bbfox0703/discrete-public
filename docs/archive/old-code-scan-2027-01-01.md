# 久未改版程式碼的掃描：低度問題（2027-01-01，`dev` @ `d61fc27`）

> 72 筆全部在 build 1648 修正（`[OLD-CODE-LOW-2027-01-01]`）。本檔是掃描時的原文，不再更新；行號指 `d61fc27`。
>
> 掃描共確認 103 筆。1 筆高度與 30 筆中度已在 build 1647 修正（`[OLD-CODE-BUGS-2027-01-01]`）；這裡是其餘 72 筆低度問題。
> 查核：executed = 執行程式碼重現；traced = 沿程式碼逐步確認；documented_api = 依官方文件。「修法」若與「查核修正」不同，以後者為準。

### BUG-13 · The pose re-read after an action overwrites the action's own error, including the 'character may be frozen' warning

- **位置**：`ui/UnityDumpUI/ViewModels/TeleportViewModel.cs:655`　**分區**：player-scene-teleport#4　**查核**：executed
- **情境**：The player target has a CharacterController. The user fires a Recall hotkey in the game and alt-tabs at once. The disable call ran, the game pauses, and the re-enable times out after 8 s. The warning is set, the follow-up pose read times out too, and the only message left is 'Read pose failed: main-thread queue drain timeout'. Back in the game the character cannot move, and nothing tells the user why or that re-running fixes it.
- **依據**：RunActionAsync (:653-656) sets the action error and then always calls RefreshPoseInternalAsync, which overwrites StatusMessage when the read fails (:672-677). Run with a CharacterController target whose set_enabled(true) timed out: the status went from 'teleported, but FAILED to re-enable the CharacterController ... may be frozen' to 'Read pose failed: main-thread queue drain timeout', and the second text was final.
- **修法**：Let RefreshPoseInternalAsync return the read error and have RunActionAsync append it, keeping the action's error first. Only Refresh / Set Target should set the message from the read.
- **查核修正**：Downgraded from medium. The frozen-character case needs the game to pause in the few frames between the disable and the re-enable call and then stay paused for both 8 s timeouts. The warning is visible until the pose read times out, and the re-enable failure is also written to the log. If the game is paused from the start, the disable itself is aborted and nothing is frozen; both messages then give the same cause.

### BUG-14 · Adding a bookmark after a failed load still overwrites the unreadable file and drops all earlier bookmarks

- **位置**：`ui/UnityDumpUI.Core/Services/BookmarkStore.cs:106`　**分區**：player-scene-teleport#5　**查核**：executed
- **情境**：On connect an antivirus or backup tool holds bookmarks.<game>.txt for a moment, so the list shows empty. The user pins one instance: the file now holds only that pin. Pinning, deleting or a re-anchoring Recall once more overwrites the .bak too, and the earlier bookmarks cannot be recovered.
- **依據**：BookmarkStore.Save:106 refuses only when the new list is empty. Run with the real class: two saved bookmarks, Load while the file was held with FileShare.None, insert one, Save. The file then held only 'new' and .bak still had the old ones. A second Save replaced .bak and the old entries were gone. LiveInspectionViewModel.OnGameKeyChanged and BookmarkCurrent follow exactly this path. docs/audit-2026-08-13.md F-5 describes this same read-fail, add-one, save chain and marks it FIXED, but its guard and test Save_AfterUnreadableLoad_DoesNotWipeTheFile cover only the empty list, so this is a gap and not a decision.
- **修法**：When the path is in _unreadable, have Save re-read the file first and merge the old entries with the new list (skip the save if it is still unreadable), or reload in the VM before persisting.
- **查核修正**：Downgraded from medium. It needs an exclusive lock exactly at connect that is gone by the time of the pin; if the lock persists, File.Replace fails and nothing is lost. After the first save the old list can still be recovered by hand from .bak, which the code comment names as the intended safety net. Permanent loss needs a second save.

### BUG-15 · A bookmark whose label starts with '#' is lost on the next load

- **位置**：`ui/UnityDumpUI.Core/Services/BookmarkStore.cs:156`　**分區**：player-scene-teleport#6　**查核**：executed
- **情境**：The user pins an instance with the label '#1 boss'. It appears in the list for this session. After a reconnect or restart it is missing, and the next save rewrites the file without it, so it is gone for good.
- **依據**：Format writes the label first, Clean strips only '|', CR and LF, and Parse:156 skips any line that starts with '#'. Run with the real class: saving labels '#1 boss' and 'ok' and loading them back returned only 'ok'. The next save then drops the lost one from the file.
- **修法**：Treat only the known header as a comment (for example skip a '#' line only when it does not split into 6 fields), or escape a leading '#' in Clean and undo it in Parse.
- **查核修正**：The first suggested fix is wrong. The header line '# Discrete Inspector bookmarks (label|assembly|namespace|class|address|isGameObject)' itself splits into exactly 6 fields (checked), so 'skip # only when it does not split into 6' would load the header as a bookmark. Compare with the exact header text, or escape a leading '#' in Clean and undo it in Parse.

### BUG-16 · While a hotkey row is capturing, pressing an already registered combo runs its teleport action instead of being captured

- **位置**：`ui/UnityDumpUI/ViewModels/TeleportViewModel.cs:992`　**分區**：player-scene-teleport#7　**查核**：traced
- **情境**：Global hotkeys are on and a target is set. The user clicks Set on 'Save marker 2' and presses Ctrl+Num1, which belongs to 'Save marker 1'. Marker 1 is silently overwritten with the current pose (Alt+Num1 would teleport the player), the row still says 'Press keys...', and no conflict message appears.
- **依據**：BeginCaptureHotkey (:872-880) leaves every registration live, and OnHotkeyPressed (:992-1006) has no check for _capturingRow. A combo claimed with RegisterHotKey goes to the registering thread as WM_HOTKEY and the key press is not delivered to the focused window, so MainWindow's tunnel KeyDown handler never sees it. The code relies on the same fact in RequiresModifier ('claimed OS-wide and stop the user typing that character anywhere'). The unit tests for the same-combo and taken-combo branches call ApplyCapturedKey directly, so they do not show that those branches are reachable with live hotkeys.
- **修法**：Unregister all hotkeys when capture begins and register them again when it ends or is cancelled, or in OnHotkeyPressed route the combo into the capture when _capturingRow is not null.
- **查核修正**：The RegisterHotKey delivery rule is known Win32 behaviour and was not run here. The action has an effect only when connected with a target set; otherwise Guard only sets a status message. Hotkeys must also be enabled, which is off by default.

### BUG-17 · Movement prompt 'Building the object pool...' stays on screen after the sample fails to start

- **位置**：`ui/UnityDumpUI/ViewModels/TeleportViewModel.cs:464`　**分區**：player-scene-teleport#8　**查核**：executed
- **情境**：The user clicks 'Detect by movement' while the game is paused in the background. The call aborts with the drain-timeout hint, but the bold orange line 'Building the object pool...' stays visible, also after disconnecting, as if the scan were still running.
- **依據**：MovementStatus is set at :458, and the returns for !sample.Ok and for no tracks leave through a finally that does not clear it. ResetForNewConnection does not clear it either. Run against a pipe that answers with the drain timeout: MovementStatus stayed 'Building the object pool...' with MovementDetecting false, and it was still there after ResetForNewConnection. The TextBlock in MainWindow.axaml is gated only on non-empty text, and its comment expects the view model to clear it on failure.
- **修法**：Set MovementStatus = string.Empty in the finally block.
- **查核修正**：The next 'Detect by movement' run that passes this stage clears it.

### BUG-18 · One failed pose read removes the driver line for good

- **位置**：`ui/UnityDumpUI/ViewModels/TeleportViewModel.cs:697`　**分區**：player-scene-teleport#9　**查核**：executed
- **情境**：The target is CharacterController-driven. The user presses Refresh while the game is unfocused and the read times out. After focusing the game and refreshing again the position is back, but 'Driver: CharacterController (...)' is missing until Set Target is run again, so the user can no longer see which write path is used.
- **依據**：ClearPose (:692-698) empties DriverText, RefreshPoseInternalAsync calls it on any failed read, and DriverText is set only in SetTargetAsync. Run with a CharacterController target: after one failed read, a good Refresh restored the position but DriverText stayed empty, although the controller still uses the CharacterController path.
- **修法**：Clear DriverText only where the target is dropped (Set Target failure, ResetForNewConnection), or set it again from _controller.Driver on a successful read.
- **查核修正**：Display only; the write path is not affected.

### BUG-19 · Auto-detect rates player-ish classes with 2-4 live instances as High confidence

- **位置**：`ui/UnityDumpUI.Core/Services/PlayerLocator.cs:1787`　**分區**：player-scene-teleport#10　**查核**：executed
- **情境**：A game without a Player tag or CharacterController has a class 'UnitActor' with 3 live NPC instances. Two of them are listed as 'High', and the status says the best guess is on top instead of showing the low-confidence advice to use movement detection. The user teleports an NPC.
- **依據**：UserClassScanAsync emits 'class:Name(count)' for 1 to 4 instances, and ClassifyConfidence (:1784-1788) treats every 'class:' source as strong. Run with class UnitActor and 3 instances: two rows came out as 'High', score 30, and the status was 'best guess is on top'. docs/teleport.md (Confidence), the PlayerConfidence.High doc and the comment above the method all limit High to a single-instance user class, so this contradicts the recorded rule. No test asserts High for several instances.
- **修法**：Count a 'class:' source as strong only for a single instance (for example carry the instance count or a Strong flag on PlayerSignalHit); otherwise return Medium.
- **查核修正**：The Sources column does show the instance count, for example class:UnitActor(3), and the score is the low 30, so the user has some hint.

### BUG-20 · A hotkey whose first registration failed cannot be retried with the same combo

- **位置**：`ui/UnityDumpUI/ViewModels/TeleportViewModel.cs:940`　**分區**：player-scene-teleport#11　**查核**：executed
- **情境**：Ctrl+Num1 was in use by another program when hotkeys were enabled, so the row shows the warning mark. The user closes that program, clicks Set and presses Ctrl+Num1 again. The status says 'Save marker 1 is already Ctrl+Num1.', but the hotkey still does nothing until the Enable checkbox is switched off and on.
- **依據**：RegisterAllHotkeys keeps the failed binding in _bindings with Conflicted = true, and ApplyCapturedKey (:940-945) returns early on an equal binding without looking at _hotkeyRegs. Run with a fake service that first refused Ctrl+Num1 and then allowed it: pressing the combo again gave 'Save marker 1 is already Ctrl+Num1.', no RegisterSpecific call was made, and the warning mark stayed.
- **修法**：Take the no-op branch only when hotkeys are disabled or _hotkeyRegs contains the action; otherwise go on to TryRegister.
- **查核修正**：Toggling Enable is not the only way out: Clear followed by Set with the same combo also registers it (checked). The test Rebind_SameComboAsCurrent_IsNoOpNotConflict covers only the case where the registration is live, so it does not make this intended.

### BUG-21 · A failed read of the hotkey file is treated as 'all cleared', and the next rebind overwrites the saved bindings

- **位置**：`ui/UnityDumpUI/Services/TeleportHotkeyStore.cs:55`　**分區**：player-scene-teleport#12　**查核**：executed
- **情境**：At startup a backup or antivirus tool holds teleport-hotkeys.txt. All nine rows show as unbound. The user binds one key, and the file now contains only that binding; the other custom bindings are lost.
- **依據**：TeleportHotkeyStore.Load returns an empty map on any exception. LoadHotkeys (:759-766) sees Exists == true, clears the defaults and accepts the empty map. ApplyCapturedKey and ClearHotkey then call Save, which rewrites the file in place with no backup. Run with the file held with FileShare.None during LoadHotkeys: 0 rows were bound, and after binding one key the file held only 'back=2,120'; the three earlier bindings were gone.
- **修法**：Let Load report a read failure separately from an empty file; on failure keep the defaults in memory and do not save until a re-read succeeds. Write through a temp file + File.Replace.
- **查核修正**：It needs an exclusive lock at the moment the window is built, so it is rare. The documented rule 'an existing file, even an empty one, is respected' covers a file the user cleared, not a failed read.

### BUG-22 · "List this field across instances" on a Vector3 / Quaternion / Color / Rect field shows an empty Value column

- **位置**：`ui/UnityDumpUI.Core/Services/ProtocolModels.cs:513`　**分區**：rpc-models-calls#3　**查核**：traced
- **情境**：The user right-clicks a `Vector3 spawnPos` row and picks "List this field across instances...". The window lists every instance and says e.g. "37 live", but every Value cell is blank. Nothing matches a value filter, and Copy value does nothing.
- **依據**：decodeField returns only `fields` for the listed UnityEngine structs (ExportAPI.cpp kVs table), and the handler copies those keys into the row. ListFieldValueRow (ProtocolModels.cs ~513) has no `fields` property, so the data is dropped and FormatValue returns string.Empty. InspectorFieldOffsetResolver returns Ok for a ValueStruct row, and a test asserts that. The comment in that test says the DLL will show a pointer-size word for Vector3, which is out of date. It does not decide on a blank cell.
- **修法**：Add `[JsonPropertyName("fields")] public List<WalkedField>? Fields` to ListFieldValueRow, and let FormatValue render it as "(x, y, z)" from the member values.
- **查核修正**：Workaround: expand the struct and list x, y or z separately; that works. Other custom structs show a raw pointer word, as documented.

### BUG-23 · A float/double field holding NaN or Infinity is shown as an empty cell, and Write value seeds it with 0

- **位置**：`ui/UnityDumpUI/ViewModels/LiveInspectionViewModel.cs:2752`　**分區**：rpc-models-calls#4　**查核**：executed
- **情境**：A game keeps `float nextAttack = Mathf.Infinity` or uses float.NaN as an "unset" marker. The Inspector row, the float[] slots and "Field across instances" show a blank value with no error, as if nothing had been read. "Write value..." shows an empty Current and a prefilled 0, so pressing Write replaces Infinity with 0.
- **依據**：decodeField stores a raw float/double with no finite check, and pipe-protocol.md:1984-1987 says nlohmann turns non-finite values into null. Ran System.Text.Json: null into `JsonElement?` gives HasValue=false. So FormatDisplay, FormatArrayElement and FormatValue skip the value, find no ptr and return "", and their JsonValueKind.Null arms cannot be reached. SeedEditor then sets FloatText to "0". value_kind exists only for il2cppGetMetadataTypeFields.
- **修法**：In decodeField, add a `value_kind` ("nan" / "infinity" / "-infinity") beside the null value, as the metadata command does, and add it to the three DTOs. Render it in FormatDisplay, FormatArrayElement and FormatValue. In the write dialog, leave the editor empty when the current value is not finite.
- **查核修正**：Infinity is replaced by 0 only if the user presses Write on the prefilled 0. SetFieldValueParser refuses non-finite input, so Infinity cannot be written back from this dialog.

### BUG-24 · Write value silently truncates a fractional number typed for an integer field

- **位置**：`ui/UnityDumpUI/ViewModels/FieldWriteViewModel.cs:212`　**分區**：rpc-models-calls#5　**查核**：executed
- **情境**：For an Int32 field the user types 1.5 (or 2.9) in Write value and clicks Write. When the box loses focus, the "0" format redraws it rounded (2, or 3), but 1 (or 2) is written to the game. No error is shown.
- **依據**：Ran a headless Avalonia 12.2.2 NumericUpDown with FormatString="0", Increment=1 and the same bindings. ParsingNumberStyle is Any. Typing 1.5 leaves the view model at 1.5, and after focus moves to the button the box shows 2 while the cast sends 1. 2.9 shows 3 and sends 2; -1.7 shows -2 and sends -1. FieldWriteViewModel.BuildWireValue casts with (long)number / (ulong)number and has no whole-number check, so the DLL's fraction guard never sees the fraction.
- **修法**：In the Integer case, when `decimal.Truncate(number) != number`, set error = "enter a whole number" and return; or set ParsingNumberStyle="AllowLeadingSign" on the NumericUpDown.
- **查核修正**：The Truncate check in BuildWireValue is the better fix. ParsingNumberStyle="AllowLeadingSign" alone would also refuse surrounding spaces.

### BUG-25 · Closing the Field references / Field across instances window leaves its scan running and the bulk pipe occupied, while the gate says it is free

- **位置**：`ui/UnityDumpUI/ViewModels/FieldReferencesViewModel.cs:81`　**分區**：rpc-models-calls#6　**查核**：traced
- **情境**：In a large game the user opens "Find field references" or "List this field across instances", sees that it takes long, and closes the window. The game goes on scanning. The user then presses Find instances or Take snapshot: the button is enabled, but the operation only shows busy and does not start until the abandoned scan ends. Its own progress does not explain the wait.
- **依據**：Both windows start the scan on Opened and call Cleanup() on Closed. Cleanup cancels the local CTS and disposes the bulk lease, and sends no cancelScan. PipeClient.SendWithTelemetryAsync ignores ct once the request is written and holds _gate until the reply (ReadTimeout is infinite by default). Both commands are in BackendAdapter.BulkCommands, so the next bulk RPC waits on the same gate while BulkOperationGate.IsBusy is false. CancelScanAsync is called only from the Inspector, Snapshot and Value Search view models, and EnterFindLaneAsync waits only for the Inspector's own find (_findEnded). Both DLL handlers own a ScanCancel::Scope, so they could be stopped.
- **修法**：In Cleanup(), when IsBusy is true, call `_ = _backend.CancelScanAsync()` after cancelling the CTS, and let RefreshAsync's finally block release the lease when the reply has arrived instead of disposing it at once.
- **查核修正**：The effect is an unexplained wait, not wrong data. Send the cancel only when IsBusy is true: the freeze loop's re-enumeration runs without a lease, and a cancel sent then could stop another tab's scan.

### BUG-26 · Field references shows "+0xFFFFFFFFFFFFFFFF (-1 bytes)" as the offset of a [ThreadStatic] field

- **位置**：`ui/UnityDumpUI/ViewModels/FieldReferencesViewModel.cs:197`　**分區**：rpc-models-calls#7　**查核**：traced
- **情境**：On a Mono game, the user right-clicks a [ThreadStatic] static field in the Browser or Symbol Finder and picks Find field references. The IL scan returns its rows, and the header shows "Offset: +0xFFFFFFFFFFFFFFFF (-1 bytes)", which looks like a real but absurd offset.
- **依據**：The Mono findFieldReferences handler sends NormalizeFieldOffset(f.offset), which is -1 for a thread-static field (ExportAPI.cpp:5059). NullableLongFieldOffsetJsonConverter returns -1 unchanged. FieldReferencesViewModel formats any non-null long with {off:X}, which prints 16 F digits for -1, and the label shows when it is not null.
- **修法**：Use `result.Field?.Offset is long off and >= 0 ? ... : null`, or show "thread-static" when the value is negative.
- **查核修正**：Mono only. On IL2CPP ResolveStaticField refuses a thread-static field with an error (IL2CPPFieldXref.cpp:358), so the label is never set. On Mono the offset is -1 only once the class has its vtable.

### BUG-27 · An empty string is shown as a pointer, so two empty strings compare as different

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:3518`　**分區**：snapshot#4　**查核**：executed
- **情境**：A string field is "" in snapshots from two game sessions. String.Empty lives at a different address each time, so a cross-session diff or SPC 'unchanged' treats the field as changed (ptr=0x... -> ptr=0x...). In a normal diff "" -> "Bob" shows an address as the old value rather than an empty string.
- **依據**：ManagedString.h DecodeStringSlot always sets ptr and sends string:"" for a zero-length string. SnapshotViewModel.cs:3518 uses IsNullOrEmpty, so the value falls through to ptr=. With {ptr:0xE0,string:""} and then {ptr:0xE8,string:""} the real DiffAsync reported 'nm ptr=0xE0 -> ptr=0xE8' as a changed Pointer row. FormatArrayElement has the same test. No test or doc records this as intended.
- **修法**：Test StringValue is not null (and el.String is not null) and render "" as an empty quoted string.
- **查核修正**：The cross-session diff drops instance rows by default and Mono never reads static values, so the false change needs IL2CPP static capture, forced instances, or a second empty string object. The address shown instead of "" happens in any diff. Null strings still render as ptr=0x0, which the proposed fix leaves as is.

### BUG-28 · Assembly scope is split on spaces, so an assembly picked with a space in its name captures nothing

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:1199`　**分區**：snapshot#5　**查核**：executed
- **情境**：A game has an assembly definition named "My Game Scripts". The user picks it in the scope dropdown and takes a snapshot. The request carries "My", "Game" and "Scripts", none of which exist, so the capture reports success with none of that assembly's classes. No such assembly was found in the locally installed games, so this is rare.
- **依據**：OnSelectedScopeAssemblyChanged (SnapshotViewModel.cs:689-699) appends the picked name and splits on ',' and ';' only, while TakeSnapshotAsync (1198-1199) also splits on space and tab. With the scope text 'My Game Scripts' the request sent was assemblies:["My","Game","Scripts"]. Both backends skip names they cannot resolve with a bare continue (ExportAPI.cpp:~4021 and the 8101-8165 block) and report no missing assemblies for snapshots.
- **修法**：Split on ',' and ';' with TrimEntries, as the picker handler does (plus newline if wanted).
- **查核修正**：The result is not entirely silent: if nothing resolves, the status line shows 0 classes. The comment at 1194 states that whitespace-separated input is accepted, so dropping the space separator changes that; the placeholder text only promises commas. Matching against KnownScopeAssemblies before splitting on spaces would keep both.

### BUG-29 · Array cap 0 is accepted by the capture window but captures 256 elements per array

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:1206`　**分區**：snapshot#6　**查核**：executed
- **情境**：To keep a snapshot small the user sets Array cap to 0. The capture stores up to 256 elements for every array, more than with any setting from 1 to 255, and on x86 more than the safe default of 64.
- **依據**：CaptureWindow.axaml gives the Array cap Minimum="0", and SnapshotViewModel.cs:1206 sends 256 when ArrayCap is not above 0. With ArrayCap=0 on a 32-bit game the request carried arrayCap:256. The DLL accepts 0 (ExportAPI.cpp:3909-3910 and 8037-8038 have no lower default) and walkArrayElementsInline then captures nothing. The tooltip does not mention the substitution.
- **修法**：Pass ArrayCap through when it is >= 0, or set the control's Minimum to 1.
- **查核修正**：Passing 0 through is not clean on its own: walkArrayElementsInline answers length 0 for cap 0, so once snapshot#2 is fixed every array would read '[0 elements, empty]'. Either set Minimum to 1, or also make the DLL report the real length for cap 0.

### BUG-30 · The note that array element-field capture was disabled by the DLL is overwritten before it can be read

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:1232`　**分區**：snapshot#7　**查核**：executed
- **情境**：On a 32-bit game the user ticks array element-field capture without explicit targets. The DLL turns it off, the note is replaced by 'Streaming chunk 1/N' almost at once, and the finished status reads as a normal success. The user then finds no element fields and has no explanation.
- **依據**：The note is written to StatusMessage at SnapshotViewModel.cs:1230-1235. The chunk loop overwrites it at ~1432 and the final status (~1611) does not include it. The captured StatusMessage sequence was Note, 'Streaming chunk 1/1', 'Snapshot #1 ...' with no mention of the disabled option. The note is not logged either.
- **修法**：Keep the note in a local variable and append it to the final status line, as is done for the PARTIAL note.
- **查核修正**：The checkbox tooltip and the Targets placeholder in CaptureWindow.axaml already say that a 32-bit game needs explicit targets, so the user has some explanation.

### BUG-31 · A label edited while a capture is running goes to the wrong snapshot and differs between the list and the database

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:1465`　**分區**：snapshot#8　**查核**：executed
- **情境**：The user starts a capture labelled 'before' and, while it streams, types 'after' for the next one. The finished snapshot appears as 'after' and the box is emptied. After a restart the same snapshot is listed as 'before'.
- **依據**：Streaming mode writes PendingLabel to the DB row at SnapshotViewModel.cs:1304, reads it again for the envelope at 1465 and clears it at 1571. The Label TextBox in CaptureWindow.axaml:63-65 has no IsEnabled binding. Changing PendingLabel from 'before' to 'after' during the first chunk gave list='after', db='before' and an empty box.
- **修法**：Read the label once at the start and use that copy for both the DB row and the envelope. Clear PendingLabel only if it still equals the copy.
- **查核修正**：The DB row is written after snapshotBegin returns, so a label typed during the heap walk goes into both places and is consistent, though still on the running capture. With auto-save off there is no mismatch, only the wrong label.

### BUG-32 · Run button of the snapshot group scan is not re-evaluated when another bulk operation ends

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:120`　**分區**：snapshot#9　**查核**：executed
- **情境**：While a value scan is running the user switches the Snapshot tab to group mode or picks snapshot A, so Run is evaluated as disabled. When the scan finishes the button stays grey until the user changes the selection or toggles the mode.
- **依據**：CanRunSnapshotGroup uses BulkBusyElsewhere (SnapshotViewModel.Group.cs:177-179), but the gate handler at SnapshotViewModel.cs:119-120 only notifies TakeSnapshotCommand. In the test, CanExecute went from False to True when another lease was released and CanExecuteChanged was raised 0 times. Avalonia 12.2.2 Button (decompiled) caches _commandCanExecute and re-evaluates only on CanExecuteChanged, a Command or CommandParameter change, or attaching to the logical tree. ValueSearchViewModel.cs:52-56 notifies its group command from the same handler.
- **修法**：Also call RunSnapshotGroupCommand.NotifyCanExecuteChanged() in the gate handler.
- **查核修正**：It only happens when the command was last evaluated while another operation held the gate, for example by switching to group mode or picking snapshot A during a scan.

### BUG-33 · Changes in 64-bit integers above 2^53 are shown as delta 0 and filed under Other changed

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:3835`　**分區**：snapshot#10　**查核**：executed
- **情境**：An Int64 field (a unique id, or DateTime ticks around 6.4e17) goes from 638000000000000001 to 638000000000000002. The diff shows two different values with delta 0, and the row disappears when only Increased is ticked. In group results an 18-digit id is displayed rounded.
- **依據**：ClassifySide parses to double and ComputeDelta (SnapshotViewModel.cs:3831-3844) returns "0" when the doubles are equal. The real diff showed 'id 638000000000000001 -> 638000000000000002 d=0 Numeric'. ClassifyChangedDirection (2400-2411) then returns OtherChanged. SnapshotGroupEngine.MakeValueElement writes the double, which serialises as 6.38E+17. The value locator already handles values from 2^53 by text (class-pivot.md:869), so the loss is not a general decision.
- **修法**：When both texts parse as Int64/UInt64 (or decimal), compute the delta and direction from those. In MakeValueElement write the original numeric text.
- **查核修正**：The OtherChanged fallback for old == new is deliberate and commented (2394-2399), and GroupMatch.cs notes precision loss above 2^53 as a known caveat, so the plain defects are the delta of 0 and the rounded group value. Differences larger than the double spacing (128 at 6e17) still get the right direction, so DateTime ticks are normally unaffected.

### BUG-34 · Database size in the status line stays at the old value after a settings change prunes snapshots

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:432`　**分區**：snapshot#11　**查核**：executed
- **情境**：The DB holds 12 GB. The user lowers the size limit to 5 GB in snapshot settings and applies it. Old snapshots are pruned, but the line still reads about 12 GB / 5 GB until the next capture or reconnect, as if pruning had not worked.
- **依據**：ApplySettingsAsync awaits AutoPruneAndMaybeVacuumAsync (SnapshotViewModel.cs:432) and then only raises DbStatusLine (434), which shows the cached _dbTotalBytes. AutoPruneAndMaybeVacuumAsync does not refresh it, and the other callers do so themselves (253, 1514, 2112). After ApplySettingsAsync with a 1-byte limit, one of two rows was pruned, the cached total stayed 722 and the real total was 361. The summary of RefreshDbStatusAsync says it is called after every prune.
- **修法**：Await RefreshDbStatusAsync after the prune, before raising DbStatusLine.
- **查核修正**：The saved count in the same line does update, and StatusMessage says how much was pruned. It only affects the path where the DB folder is unchanged; a folder change reopens the store and refreshes.

### BUG-35 · The snapshot memory total does not fall when snapshots are unloaded

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:3066`　**分區**：snapshot#12　**查核**：executed
- **情境**：The user loads four large saved snapshots for diffs and the older ones are evicted from memory. The banner still adds all four to 'total UI memory', and dropping an already unloaded one reports memory freed that was not in use.
- **依據**：Unload() (SnapshotViewModel.cs:3060-3078) keeps _fieldValueCount, and EstimatedMemoryBytes (3101-3102) is computed from it. After unloading both snapshots TotalSnapshotsMemoryBytes stayed 24000. EvictUnusedEnvelopes (1872) and SnapshotLease raise the banner after an unload, so a drop was intended. The upper-bound comment (3090-3100) is about ReleaseFieldIndex, where Classes stay in memory, not about a full unload.
- **修法**：Return 0 from EstimatedMemoryBytes when ClassesLoaded is false, or reset _fieldValueCount in Unload.
- **查核修正**：Returning 0 when unloaded fits the RAM advisories, because SpcQueryViewModel.cs:335-342 and PivotViewModel.cs:1255-1257 fall back to PersistedBytes * 50 at 0. DisplayName also shows this estimate, so it needs a change notification on load and unload.

### BUG-36 · Field statistics, filter result line and cross-session banner stay on screen after the snapshot store is switched

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:296`　**分區**：snapshot#13　**查核**：executed
- **情境**：The user diffs two snapshots of game A, then connects to game B. The diff grid is empty, but the top-field statistics, the 'showing N of M rows' line and any cross-session warning still describe game A.
- **依據**：CloseStoreAsync (SnapshotViewModel.cs:290-308) clears DiffRows and FilteredDiffRows directly and does not call RebuildFilteredRows, RecomputeFieldStats or UpdateCrossSessionBanner. After a diff and OnGameDbContextAsync for another game the values were rows=0, FieldNameStats=3, FilterResultLine='Filter: 3 of 3 rows...' and CrossSessionBanner still set. The elements are bound in MainWindow.axaml:2831, 2845-2851 and 3168, and the strip that holds FilterResultLine stays visible because the switch sets StatusMessage.
- **修法**：Clear FieldNameStats, FilterResultLine and CrossSessionBanner together with DiffRows, in one helper also used when snapshots are dropped.
- **查核修正**：DropOne (1919-1936) and ClearAll (2185-2202) clear the statistics and the filter line but also leave CrossSessionBanner set.

### BUG-37 · Persistence label of a snapshot stays at 'saved (load on diff)' after it has been loaded

- **位置**：`ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs:600`　**分區**：snapshot#14　**查核**：executed
- **情境**：The user diffs a snapshot restored from the DB. Its classes are now in memory, but the list still says 'saved (load on diff)'. After a manual save the label shows 'saved' without its size until something else refreshes the row.
- **依據**：ClassesLoaded and PersistedBytes are plain auto-properties, and LoadClassesIntoAsync sets ClassesLoaded at SnapshotViewModel.cs:600 without a notification. Around a diff, PersistenceStatus changed from 'saved (load on diff)' to 'saved' with 0 PropertyChanged events, so the bound text at MainWindow.axaml:2978 and 2984 stays old. In the save path PersistedBytes is set after PersistedId and IsDirty (~2103-2105); both notifications showed 'saved' without a size while the final value had one.
- **修法**：Make ClassesLoaded and PersistedBytes raise PersistenceStatus in their setters.
- **查核修正**：The label is in the 'A status' / 'B status' text of the Store strip, not in the snapshot list, and is visible only while that strip is open. Reselecting the snapshot refreshes it.

### BUG-38 · Auto-hide engine noise hides the game's own classes named System*, Mono*, Spine* and similar

- **位置**：`ui/UnityDumpUI/ViewModels/ClassFacetFilter.cs:109`　**分區**：pivot-spc-scoring#6　**查核**：executed
- **情境**：In Symbol Finder, search and press the auto-hide noise button in a game whose classes have no namespace. `SystemManager` or `MonoPlayer` disappears from the results.
- **依據**：ClassFacetFilter.IsNoise is a plain StartsWith over 'System', 'Mono', 'Spine' and others, and SymbolFinderRow.ClassDisplay is the bare class name without a namespace. Ran IsNoise: SystemManager, MonoPlayer, MonoBehaviourEx and SpineController are all true, Game.X is false. RefilterMatches skips hidden rows. The same fault in 'Ignore system assemblies' was treated as a bug and fixed (dev-log line 398; ValueSearchViewModel.IsSystemName now checks the boundary). The facet tests cover dotted names only.
- **修法**：Match only when the prefix is the whole name or is followed by '.', as the Value Search system-name check does.
- **查核修正**：Regraded to low: it happens only when the user presses 'Auto-hide engine noise', the hidden classes appear as ticked boxes in the same flyout, and Clear undoes it. The hidden set does persist across later searches. In the fix, 'Unity.' and 'DG.' already end in a dot, so a 'followed by a dot' test must not be applied to them literally.

### BUG-39 · Fields and suggested key of the previous class are kept when another class is loaded

- **位置**：`ui/UnityDumpUI/ViewModels/PivotViewModel.cs:834`　**分區**：pivot-spc-scoring#9　**查核**：executed
- **情境**：Load `Player.money`, then load `Enemy.hp` from the locator. The value fields become 'money, hp', and every row of the Enemy pivot has an extra empty `money` entry. 'Apply suggested key' can insert the previous class's key fields.
- **依據**：UseLocatorHit and UseInterestRow append to ValueFieldsText after changing ClassFqn, UseShortlistRow and ReceiveClassHandoff leave the lists alone, and OnClassFqnChanged clears neither the lists nor _suggestedKey. Ran it: with 'money' present, a hit on another class gave ValueFieldsText='money, _value' and each row had an extra empty 'money' line. After changing ClassFqn to another class, ApplySuggestedKey still wrote the old key '_type, _value'.
- **修法**：When the handoff changes the class, clear the key, value and inner field lists, the scores and _suggestedKey before filling in the new values.
- **查核修正**：The old fields are visible in the Pivot query dialog, and the '_value' line itself stays correct. Appending is right while the class is unchanged (several hits on one class), so clear only when the class really changes. UseInterestRow already replaces the key fields when the row has any.

### BUG-40 · Keyword scoring does not split nested class names, so nested gameplay classes lose their class bonus

- **位置**：`ui/UnityDumpUI.Core/Services/KeywordTokenizer.cs:50`　**分區**：pivot-spc-scoring#10　**查核**：executed
- **情境**：Stat Finder on a game that keeps its data in `GameManager/PlayerData`: fields there rank below identical fields of a top-level class, and one that needs the class bonus to reach the threshold is missing from the default list. The ranking loss was reproduced; the drop below the threshold is derived from the code.
- **依據**：KeywordTokenizer splits only on '_' and '-' plus case changes. DescribeClass on both backends builds 'Outer/Inner' (IL2CPPClassWalker.cpp, MonoClassWalker.cpp:69), and dumpClassInfo sends that as name (ExportAPI.cpp:3813, :7959). Ran it: 'GameManager/Player' gives game|manager/player. saveSlot scored 5 in 'PlayerData' and 3 in 'Outer/PlayerData', which is below the field threshold of 4. The method Add scored 5 in 'GoldManager' and 0 in 'Shop/GoldManager'. No tokenizer test asserts the slash behaviour.
- **修法**：Treat '/', '.', '+' and '`' as separators.
- **查核修正**：The drop below the threshold is executed, not just derived. Methods suffer more than fields, because the class tokens are part of the match there and a generic verb can vanish completely. Fields whose own name hits a strong keyword (hp, gold) stay in the list. Only the two tokens next to the '/' are lost. The '`' separator is harmless but has little effect.

### BUG-41 · A bound that does not parse is silently dropped in SPC Range and Delta range

- **位置**：`ui/UnityDumpUI/ViewModels/SpcQueryViewModel.cs:309`　**分區**：pivot-spc-scoring#11　**查核**：executed
- **情境**：The user enters Range 10,000 to 12000. The query runs as 'anything up to 12000' and returns a large set of unrelated fields with no message.
- **依據**：ParseOperand uses NumberStyles.Float, which rejects thousands separators and returns null; validation complains only when both bounds are null (SpcQueryViewModel.cs:309); Range and DeltaRange treat null as open. Ran single mode: Range '1,100' to '1200' gave 60 matches and no error, against 10 with '1100'. Group mode built Operand=null, Operand2=12000 from '10,000'/'12000'. One open bound is a tested feature, but for an empty box, not for unreadable text; lessons-learned (29d-polish) asks for explicit operand validation.
- **修法**：Report an error when an operand box is not empty but does not parse, in both single and group mode.
- **查核修正**：Exact, NotEqual and DeltaExact do report an unreadable operand, so only a range with one readable bound is affected. The values are shown in the results, so the user can notice.

### BUG-42 · Browse classes counts inline struct fields as null

- **位置**：`ui/UnityDumpUI/ViewModels/ClassShortlistEngine.cs:302`　**分區**：pivot-spc-scoring#12　**查核**：executed
- **情境**：In 'Browse classes', a transform or movement class made of Vector3 fields shows a Null% near 100, which makes it look empty and sorts it with the dead classes.
- **依據**：ClassShortlistEngine.IsNullish checks Error, Value, StringValue, ArrayElements and Ptr, but not Fields, while decodeField emits Vector3 and similar types with only 'fields' and the custom-struct path erases 'ptr'. Ran a class with two filled Vector3 fields: NullFieldRatio = 1. FormatFieldValue renders such a field as '(x, y, z)', so the comment that IsNullish mirrors its '(no value)' tail is no longer true. class-pivot.md defines the ratio as null/error/empty fields.
- **修法**：Return false from IsNullish when f.Fields has entries.
- **查核修正**：The default sort does not use Null% (presence, CV, field count), so the class is misplaced only when the user sorts by that column. No filter and no other engine reads the ratio.

### BUG-43 · SPC group results show large 64-bit integers rounded

- **位置**：`ui/UnityDumpUI/ViewModels/SpcGroupEngine.cs:205`　**分區**：pivot-spc-scoring#13　**查核**：executed
- **情境**：An SPC group hit on an Int64 such as a Steam ID or DateTime ticks shows a rounded value, possibly in exponent form, instead of the number held in the snapshot.
- **依據**：SpcGroupEngine.MakeValueElement writes the parsed double although the exact text 'newest' is passed in, and GroupSlotMatchRow shows CurrentValue.ToString(). Ran it: Int64 76561198012345679 was shown as 76561198012345680, and 638712345678901234 as 6.387123456789012E+17. The comment about values beyond 2^53 in GroupMatch.cs is about matching, not about the displayed value.
- **修法**：Write the original text with WriteRawValue when it is a valid JSON number, and fall back to the string otherwise.
- **查核修正**：Display only; which objects match is a separate matter. SnapshotGroupEngine.cs:219 calls a method of the same name, so check and fix the Snapshot group results as well. Special texts such as a quoted string must still be written as a string.

### BUG-44 · Array pivot with no rows always tells the user to retake the snapshot

- **位置**：`ui/UnityDumpUI/ViewModels/PivotViewModel.cs:1354`　**分區**：pivot-spc-scoring#14　**查核**：executed
- **情境**：The snapshot has element fields, but the user mistypes the array field or sets a key filter that matches nothing. The status says 'no captured element fields. Re-take the snapshot...', which sends them to repeat a long capture that will not help.
- **依據**：layerBHint depends only on ArrayPivotMode && matches.Count == 0 (PivotViewModel.cs:1354), while ArrayPivotEngine also returns nothing for an unknown array field or a key filter that rejects every row. Ran a snapshot with captured element fields: 1 row normally; KeyFilter 'zzz' and array field '_arx' each gave 0 rows with 'no captured element fields. Re-take the snapshot…'. The test ArrayPivot_NoCapturedElements_ZeroRowsWithLayerBHint covers only the case where the hint is right.
- **修法**：Show the hint only when the array field exists and none of its elements have Fields. Otherwise say that the array field was not found or that the filter matched nothing.
- **查核修正**：A mistyped inner key does not trigger it: such rows get the key '(missing)' and are still listed. An array that is empty or null in every instance is another case the message should tell apart.

### BUG-45 · Value Search aggregate mode: widths the value does not fit are hidden but not refined, so eliminated candidates come back on a later Next Scan

- **位置**：`ui/UnityDumpUI/ViewModels/ValueSearchViewModel.cs:847`　**分區**：browse-inspect-search#3　**查核**：traced
- **情境**：Aggregate First Scan 100. Spend/earn so the value is 70000, Next Scan exact 70000: N remaining, no Int16 rows. Next Scan 'unchanged': all Int16/UInt16 fields that held 100 from the first scan and did not change reappear in the grid and the remaining count goes up.
- **依據**：ValueSearchViewModel.cs:845-862 keeps a width that cannot hold the value or bound in survivors without refining it and without adding it to perWidth or totalRemaining. The DLL session keeps all its candidates and the old prevValue, because refineValueScan updates prevValue only when it is called. I ran the encoder: 70000 and 100000 skip int16/uint16, and -5 skips every unsigned width. A later 'unchanged', 'increased' or 'decreased' needs no argument, so it refines those sessions against the older value and their rows return. This contradicts the method's own summary ('every width and the rows stand at the same step').
- **修法**：For exact/newValue, end the session of a width the value cannot be represented in and count its candidates as removed. For range, clamp the bounds to the width's limits (or drop the session if the clamped range is empty).
- **查核修正**：The code comment says 'keep session untouched' on purpose, but only as handling for an incompatible value. No doc records the returning rows as accepted. The range case also hides true matches with a negative lower bound (-5..100 hides all unsigned fields). First Scan skips widths the same way for 'range' (:596-603), so clamping bounds should be applied there too. A fractional 'exact' value on an integer width should also count as 'no match'.

### BUG-46 · Changing the type / scan / refine combo while a value scan runs alters that scan

- **位置**：`ui/UnityDumpUI/ViewModels/ValueSearchViewModel.cs:610`　**分區**：browse-inspect-search#5　**查核**：traced
- **情境**：Start an aggregate First Scan 'exact', and while it runs switch Scan to another comparator for the next step: the remaining widths are scanned with the new comparator and the merged list mixes both. Or start an Int32 scan, pick Single while waiting, then Next Scan 100.5: the value is encoded as a float and sent to an Int32 session instead of being refused by the UI.
- **依據**：The Type, Scan and Refine ComboBoxes in MainWindow.axaml (Value Search panel) have no IsEnabled binding and no disabled parent. RunAggregateFirstScanAsync reads SelectedScanType per width (:610) and NextScanMultiAsync reads SelectedRefineType per width (:866), both after awaits. _activeSessionDataType = SelectedDataType (:498) is set after the await, so it records the type selected when the scan ends.
- **修法**：Copy SelectedDataType / SelectedScanType / SelectedRefineType into locals before the first await and use those in the loops, in _activeSessionDataType and in the status text; or disable the combos while IsBusy.
- **查核修正**：Both given examples are weaker than stated. Scan offers only 'exact' and 'range': exact->range sends no valueTo, so the DLL answers "scanType=range requires 'valueTo'" and the UI shows 'some widths errored'. Only range->exact mixes silently. 100.5 sent to an Int32 session is refused by the DLL ('value' out of range for session dataType), not misapplied. The silent harm is changing Refine during an aggregate Next Scan (e.g. unchanged->decreased), which prunes the remaining widths with the other comparator. Switching Type to an aggregate during a single scan leaves Next Scan failing with "Unsupported numeric dataType" (confirmed by running the encoder) until a new First Scan.

### BUG-47 · Inspector column sort is lost at every re-walk / auto-refresh tick, and the next header click sorts the other way

- **位置**：`ui/UnityDumpUI/ViewModels/LiveInspectionViewModel.cs:1188`　**分區**：browse-inspect-search#6（同 shell-platform#4）　**查核**：traced
- **情境**：With auto-refresh on, click the Name header: the rows sort and jump back to offset order within 250 ms-1 s. Clicking again sorts descending, because the view still believes the grid is sorted ascending. Same after Re-walk or switching instance.
- **依據**：WalkInstanceAsync does Fields.Clear() and refills in wire order, then RefilterFields, RebuildFilterFieldOptions and RestoreSelection; none of these sorts. SortTree stores no state, and its only UI caller is OnInspectorFieldsSorting. _inspectorSort (MainWindow.axaml.cs) is never reset after a walk, so ToggleDir gives descending on the next click of the same header. The auto-refresh loop (:2169-2200) re-walks at each tick. The archive note on 29e-8 describes the sort but does not record losing it as accepted.
- **修法**：Remember (member, ascending) in the VM in SortTree and re-sort the nodes at the end of the repopulate in WalkInstanceAsync, and sort newly loaded children on expand.
- **查核修正**：Auto-refresh ticks are skipped while a mouse button is down on the grid or its menu is open, so the order is lost at the first tick after the release. Children loaded by an expand after a sort also arrive in wire order.

### BUG-48 · Inspector (and Value Search) sort numeric values as text

- **位置**：`ui/UnityDumpUI/ViewModels/LiveInspectionViewModel.cs:2281`　**分區**：browse-inspect-search#7（同 shell-platform#5）　**查核**：executed
- **情境**：Inspect an object and click the Value header to find the largest number: 9 is listed above 1000. Sorting an expanded array by Name puts [10] before [2].
- **依據**：SortTree compares DisplayValue and Name with string.CompareOrdinal (:2275-2283), and DisplayValue is the raw JSON number text. I ran the same comparison: values sort as -5, -50, 100, 1000, 25, 9 and slot names as [10], [1], [2]. ValueSearchSortComparers maps CurrentValue to DataGridSortComparers.Ordinal (MainWindow.axaml.cs:625), while FieldAcrossInstancesWindow uses NumericOrString for its Value column. InspectorSortTreeTests asserts numeric order for Offset only and never locks text order for values.
- **修法**：Use the NumericOrString comparison for DisplayValue (and for ValueSearchRow.CurrentValue), and compare array slot names by index.
- **查核修正**：Do not reuse NumericOrString as it is for the Inspector column, which mixes numbers, 0x pointers, strings and 'true'. It is not transitive there: I got 0x10 < 1E-05, 1E-05 < 0.5 and 0.5 < 0x10, and List.Sort with such a comparer can give an arbitrary order or throw. Order by 'is a number' first, then by value, then by text. It also compares as double, so large Int64/UInt64 values that differ by little count as equal.

### BUG-49 · Expanding or collapsing an Inspector row while a walk is in flight is undone when the walk finishes

- **位置**：`ui/UnityDumpUI/ViewModels/LiveInspectionViewModel.cs:1157`　**分區**：browse-inspect-search#8　**查核**：traced
- **情境**：Auto-refresh at 250 ms on an object with a few expanded rows (each costs an extra RPC). Click a chevron while a walk is running: the row opens and closes again when the walk lands, or a row just collapsed opens again. The user has to click repeatedly.
- **依據**：expandedRoots and expandedPaths are filled at :1155-1164, before the walk RPC is awaited. After it, Fields is cleared and that old set is replayed (:1204-1235), while the selection is taken after the RPC on purpose (:1174-1177). ToggleExpandAsync does not check IsLoadingWalk. HoldAutoRefresh is checked only before a tick starts (:2180), so a press cannot stop a walk already in flight.
- **修法**：Build expandedRoots/expandedPaths after the RPC returns, right before Fields.Clear(), next to SelectionKeys().
- **查核修正**：For a row that needs an RPC, the usual symptom is that the click does nothing, not that the row opens and closes. PipeClient serializes calls, so the walk's answer comes first and replaces the nodes. InsertChildrenIntoFields then finds the old node at index -1 and returns (:1718-1719). 'Opens and closes again' applies to rows that need no RPC (dictionaries, already loaded nodes), and a collapse is undone as described. Moving the snapshot after the RPC fixes the collapse and no-RPC cases. An expand still waiting for its answer also needs its intent recorded, for example by counting IsLoading nodes as expanded.

### BUG-50 · Auto-refresh clears any Inspector error message within one tick

- **位置**：`ui/UnityDumpUI/ViewModels/LiveInspectionViewModel.cs:1148`　**分區**：browse-inspect-search#9　**查核**：traced
- **情境**：Auto-refresh at 250 ms, press Add in the filter builder with no value: "Enter a numeric value for X." flashes for at most a quarter of a second and the button appears to do nothing.
- **依據**：WalkInstanceAsync sets ErrorMessage = null on entry (:1148) for every caller, and the auto-refresh loop calls it at each tick while an instance is selected. AddFilterPredicate's input errors, clipboard failures, failed expands and the 'Another bulk operation is running' message of Find all use the same property. The refresh hold covers only a mouse press on the fields grid or its open menu, not the filter builder, so those messages vanish within 250 ms or 1 s. No doc records this as intended.
- **修法**：Do not clear ErrorMessage when the walk is an auto-refresh tick, or clear only an error that the previous walk itself set.
- **查核修正**：Two of the examples do not hold. Recall errors (:505) survive, because RecallBookmarkAsync calls SetTarget first, which sets SelectedInstance = null, and the loop skips a tick without a selected instance. ReadStaticFieldAsync (:2109) has no caller in the UI project, so its errors never appear. The filter-builder, clipboard, expand and busy-lane cases stand. A failed walk's own error also stays, because the loop turns itself off.

### BUG-51 · Filter builder switches to another field of the same name after a walk

- **位置**：`ui/UnityDumpUI/ViewModels/LiveInspectionViewModel.cs:761`　**分區**：browse-inspect-search#10　**查核**：traced
- **情境**：A class and its base both have an int 'level' / '_hp'. The user picks the second entry; the next walk re-selects the first. Add writes a predicate with the other field's offset, and Find filters on the wrong field without any sign of it.
- **依據**：LiveInspectionViewModel.cs:744 keeps only the Name and :760-761 re-selects FirstOrDefault(o => o.Name == prev). RebuildFilterFieldOptions runs after every successful walk (:1245), auto-refresh included. Duplicate names are a real input: SelectionKeys' own comment says DeclaredIn is needed to tell a member apart from a base member it shadows, and the walk returns DeclaredIn for inherited fields. The picker can hold the second entry, because FilterFieldOption.ToString/Display include offset and type, so the two entries are distinct. PredicateJson (:807) uses the selected option's Offset and Type. No doc or test records name-only matching as a decision; InspectorFilterResetTests uses a single 'hp' field.
- **修法**：Keep the previous option and match on Name and Offset first, falling back to Name only when no option has that offset.
- **查核修正**：Not entirely without a sign: the picker text (offset and type) and the JSON box both change to the other offset. List.Sort is unstable, so the re-selected entry is whichever same-named one sorted first, not necessarily the base or derived one. Matching Name plus Offset first is a good fix.

### BUG-52 · Filter builder refuses valid UInt64 values above Int64.MaxValue

- **位置**：`ui/UnityDumpUI/ViewModels/LiveInspectionViewModel.cs:828`　**分區**：browse-inspect-search#11　**查核**：traced
- **情境**：Pick a ulong hash/id field holding e.g. 14695981039346656037 and press Add: the builder says a numeric value is needed although one was entered.
- **依據**：s_filterNumericTypes (around :735) offers System.UInt64, but TryFormatFilterValue (:828) uses only long.TryParse for every non-float type, so a value above Int64.MaxValue returns false and AddFilterPredicate reports 'Enter a numeric value for <field>'. The DLL side already supports it: ExportHelpers.h EvalNumericFieldPredicate loads UInt64 as uint64 and CompareToJsonOperand reads is_number_unsigned operands as uint64.
- **修法**：Pass the field type and use ulong.TryParse for System.UInt64, after checking that the DLL's predicate evaluation reads unsigned JSON numbers for UInt64.
- **查核修正**：The check the fix sketch asks for is done: the DLL compares unsigned JSON numbers exactly, so only the UI parser needs to change. Workaround today: type the predicate by hand in the field-filter JSON box.

### BUG-53 · A failed Inspector expand is marked as loaded, so it is never retried

- **位置**：`ui/UnityDumpUI/ViewModels/LiveInspectionViewModel.cs:1407`　**分區**：browse-inspect-search#12　**查核**：traced
- **情境**：Expand a pointer row while the game returns an error for that object: an error shows and the chevron opens on nothing. Collapse and expand again once the object is valid: still empty and now silent, until the whole instance is re-walked.
- **依據**：Handler errors are in-band: PipeServer.cpp:347 wraps the handler's {"error":...} inside "result", so BackendAdapter.ThrowIfError does not throw and WalkInstanceResult.Error is set. LoadPointerChildrenAsync then sets ErrorMessage and returns normally (:1540-1548). ToggleExpandAsync sets IsLoaded = true (:1407) and IsExpanded = true. A later collapse and expand skips the load because of the !node.IsLoaded guard.
- **修法**：Have LoadChildrenAsync report success, and leave IsLoaded/IsExpanded false when it failed.
- **查核修正**：Only in-band DLL errors (object header unreadable, class not found) hit this. A thrown RPC or pipe error goes to the catch in ToggleExpandAsync, which returns without marking the node loaded. Re-walk, auto-refresh and re-selecting the instance rebuild the nodes and replay the expansion, so those do retry.

### BUG-54 · Symbol Finder's Search button stays greyed out after refreshing the assembly list with "all user assemblies" on

- **位置**：`ui/UnityDumpUI/ViewModels/SymbolFinderViewModel.cs:263`　**分區**：browse-inspect-search#13　**查核**：executed
- **情境**：Pick an assembly in Symbol Finder, tick "all user assemblies", type a pattern, then press Refresh above the Browser's assembly list. The Search button is disabled although everything needed is there, until the pattern or a checkbox is changed.
- **依據**：CanSearch reads Assemblies.Count when SearchAllUserAssemblies is on, and nothing notifies SearchCommand when that collection changes. I reproduced it in a headless Avalonia 12.2.2 + CommunityToolkit 8.4.2 program with the same bindings: after Assemblies.Clear() and refill the ComboBox wrote null, the button stayed disabled, and CanExecute(null) returned true. It matches AssemblyBrowserViewModel.cs:506 and the ComboBox at MainWindow.axaml:1661-1662.
- **修法**：Subscribe to Assemblies.CollectionChanged and call SearchCommand.NotifyCanExecuteChanged(), or drop the count from CanSearch and report the empty list inside SearchAsync.
- **查核修正**：The Refresh path needs an assembly to have been picked in the finder's ComboBox; without one the button stayed enabled in the experiment. By tracing, a wider trigger is connecting: with the checkbox and pattern set before the first connect, or kept across a reconnect, the list goes from 0 to N without a notification, so Search stays grey. Pressing Enter in the pattern box still works, because OnSymbolFinderPatternKeyDown calls CanExecute directly.

### BUG-55 · Typing in the Browser's assembly or class filter deselects the current item and clears what it was showing

- **位置**：`ui/UnityDumpUI/ViewModels/AssemblyBrowserViewModel.cs:1073`　**分區**：browse-inspect-search#14（同 shell-platform#3）　**查核**：executed
- **情境**：Select Assembly-CSharp and a class, then type "Assem" in the assembly filter or tick Exclude system assemblies: Assembly-CSharp is still listed, but the class list and the field/method panes go empty and the selection has to be made again. Typing in the class filter closes the open class the same way.
- **依據**：RefilterAssemblies (AssemblyBrowserViewModel.cs:1071) and RefilterClasses (:1088) start with Clear() on the ListBox ItemsSource, and SelectedItem is TwoWay (MainWindow.axaml:501-502, 558-559). A headless Avalonia 12.2.2 run of the same pattern (select, Clear, re-add the same item) left the view model property null and the ListBox unselected. OnSelectedAssemblyChanged(null) (:378) then clears Classes and SelectedClass; OnSelectedClassChanged(null) (:407) clears Fields, Methods, _currentChain and ParentChain. Nothing restores the selection. I found no doc or test that records this as intended.
- **修法**：Update the filtered list in place, or keep the selected item across the rebuild (suppress the change handlers) and restore it when it is still in the filtered list.
- **查核修正**：Same defect as shell-platform#3; count it once. It happens on every keystroke in either filter and on the 'exclude system' toggle, but only view state is lost and re-selecting reloads it.

### BUG-56 · The class-list progress bar disappears while a newer assembly is still loading

- **位置**：`ui/UnityDumpUI/ViewModels/AssemblyBrowserViewModel.cs:572`　**分區**：browse-inspect-search#16　**查核**：traced
- **情境**：Click a large assembly and then another before the first finishes: the list is empty, the progress bar is gone and the pane says 0 classes, so it looks as if the assembly has no classes until the load ends.
- **依據**：LoadClassesAsync's finally sets IsLoadingClasses = false unconditionally (AssemblyBrowserViewModel.cs:572), while LoadClassDetailAsync and the Symbol Finder guard with ReferenceEquals on their CTS. PipeClient holds a single gate and does not cancel a request already on the wire, so the superseded getClasses always completes first, and its finally runs on the UI thread while the newer call is still waiting for its own reply. The progress bar is bound to this flag (MainWindow.axaml:552) and the count label shows FilteredClasses.Count, which is 0 at that point.
- **修法**：Keep the CTS in a local and clear the flag only if ReferenceEquals(_classesCts, cts).
- **查核修正**：The bar stays visible while the old request drains and disappears only for the newer request's own duration, so it is noticeable only when the newer assembly is itself slow to list.

### BUG-57 · Method overloads window keeps saying "Searching overloads..." after the search failed

- **位置**：`ui/UnityDumpUI/ViewModels/MethodOverloadsViewModel.cs:224`　**分區**：browse-inspect-search#17　**查核**：traced
- **情境**：Open Find overloads for a class the DLL cannot resolve, or lose the pipe during the search: the red error is shown together with a status line that claims the search is still running, for as long as the window is open.
- **依據**：RefreshAsync sets StatusMessage to 'Searching overloads…' (MethodOverloadsViewModel.cs:212). The result.Error return (:222-226) and the generic catch (:253-258) set only ErrorMessage, and finally resets only IsBusy. MethodOverloadsWindow.axaml:64 binds StatusMessage with no IsBusy condition, next to the error border at :46-50. DLL errors arrive in-band as result.Error, so the early return is the normal error path.
- **修法**：Set StatusMessage to "Search failed." (or empty) in both error paths.
- **查核修正**：The IsBusy progress bar does stop, so only the text is stale, and a later successful Refresh replaces it.

### BUG-58 · Two Address Lookup entries on the same object share one CE symbol; unticking one breaks the other

- **位置**：`ui/UnityDumpUI.Core/Services/Export/AddressLookupAaScriptGenerator.cs:245`　**分區**：exporters-ce#3　**查核**：traced
- **情境**：Look up the address of hp in a player object and send it to CE, then look up mp of the same object and send it too. Tick both entries: both rows show values. Untick the first: the symbol is removed, and the mp row of the entry that is still ticked shows ?? (a freeze on it stops working) until that entry is unticked and ticked again.
- **依據**：Ran Build for two fields of one instance: the parent scripts are identical, and so is the description. The symbol is DiscreteAt_<Class>_<hex> (AddressLookupAaScriptGenerator.cs:229), and [DISABLE] is a plain unregistersymbol + dealloc. SYNC-38 covered the other generators, and no document excludes this one. In the local CE source, registersymbol deletes the old symbol and adds the new one (autoassembler.pas:4290), and activation re-resolves every record (MemoryRecordUnit.pas:2676). So after both are ticked, both child rows point at the allocation of the entry ticked last. Unticking that one frees the memory they both use.
- **修法**：Give each entry its own symbol, for example by adding the field offset and a short random or sequence suffix. That keeps the script pure assembler and independent of the Lua bridge. Otherwise release the symbol in a {$lua} block through AaLuaLoader.AppendReleaseSymbols, and release the allocation only when the symbol was released.
- **查核修正**：The scenario has the order wrong. ReinterpretAddress keeps the old base address when a name no longer resolves (MemoryRecordUnit.pas:2858-2867). Unticking the FIRST entry therefore leaves the second entry's row working until the address is forced to resolve again, for example after a table reload. The row breaks when the entry ticked LAST is unticked: the other entry is still ticked, but its row reads freed memory and shows ??. Not run in CE. A symbol per entry, as in the first fix, solves both orders.

### BUG-59 · IDA .idc export: a control character in a class or namespace name breaks the whole script

- **位置**：`ui/UnityDumpUI.Core/Services/Export/SymbolExporter.cs:242`　**分區**：exporters-ce#5　**查核**：executed
- **情境**：An IL2CPP game whose obfuscator gives one class a name with a line feed: Tools -> Export Symbols -> IDA writes a script with an unterminated string literal. IDA rejects the file with a syntax error, so none of the symbols are imported.
- **依據**：Ran RenderIdaScript with class "a\nb": it writes `MakeComm(0x1, "A:N.a` and continues `b");` on the next line, so the string literal is split. EscapeIdcString (SymbolExporter.cs:239-243) handles only backslash and quote, and BuildClassQualifier passes names through raw. CHeader.CommentText and LuaText.Comment in the same folder do handle control characters.
- **修法**：In EscapeIdcString replace control characters (below 0x20, 0x7F, U+0085, U+2028, U+2029) with a space, or pass the qualifier through the existing CHeader.CommentText first.
- **查核修正**：Not run in IDA: that IDC rejects a raw line break in a string, as C does, is assumed. No known game with such a name was found. Reusing CHeader.CommentText would give `\u000A`, whose backslash EscapeIdcString must still double; replacing control characters with a space is simpler.

### BUG-60 · Dictionary with a struct key shows a slot number or a fake pointer instead of the key

- **位置**：`dll/src/shared/ExportAPI.cpp:285`　**分區**：exportapi-shared#5　**查核**：traced
- **情境**：The Inspector expands `Dictionary<Vector2Int, Tile> grid`, a common layout in grid games. The pairs are named [#0], [#1], [#2] and so on, so the user cannot tell which cell is which. With a custom `struct Coord { int x; int y; }` the key (2,3) is shown as [0x0000000300000002], which looks like an object address.
- **依據**：Both dictionary walkers build the label with DictKeyRepr(kd, i) right after decodeField(keyDecType, keyAddr), and kd is not used again. decodeField returns `fields` for the nine listed Unity structs, and DictKeyRepr (ExportAPI.cpp:285-303) reads only string / value / ptr, so it returns '#'+index. Any other struct falls to the last branch, which reads one pointer-sized word as `ptr`, and that hex becomes the label. ShouldExpandValueStruct is called for the value only. pipe-protocol.md describes dict_key only with a string example and records no limit for struct keys.
- **修法**：When the decoded key has `fields`, join the member values into the label, e.g. `(2, 3)`. When the key is another value struct, expand it first with Capture*StructFields, as is already done for the value. Apply this to both twins.
- **查核修正**：The values, addresses, key_offset and key_type stay correct; only the key label (`name` and `dict_key`) is wrong or missing. On x86 the fake pointer is only the first 4 bytes of the key.

### BUG-61 · A Dictionary field that holds a subclass of Dictionary is reported as 'unsupported dict layout'

- **位置**：`dll/src/shared/ExportAPI.cpp:384`　**分區**：exportapi-shared#6　**查核**：traced
- **情境**：A game declares `Dictionary<string,int> stock = new SerializableDictionary()`, where SerializableDictionary derives from Dictionary<string,int>. Expanding `stock` in the Inspector or in the CE XML export shows a bare pointer with 'unsupported dict layout' and no pairs. The same field holding a plain Dictionary shows its pairs.
- **依據**：The walk is chosen by the declared type (ExportAPI.cpp:6422 and :9829), but entries / count are searched only in ReadClassInfo(ClassOfObject(dictObj)) (:382-399 and :635-649). ReadClassInfo returns a class's own fields only. For a runtime subclass of Dictionary both fields belong to the parent, so the result is 'unsupported dict layout', and no retry on the parent exists. The only recorded limit is the old mcs corlib layout (WORK-8 in docs/plan.md), which is a different case.
- **修法**：If `entries` / `count` are not found on the object's class, repeat the lookup on its parents (SehGetParent, capped at 16 levels) before giving up. The offsets are relative to the object, so nothing else changes.
- **查核修正**：It needs a field declared as Dictionary<K,V> that holds a derived object, which is uncommon. A field declared as the subclass itself never reaches this code, because IsDictionaryType matches only the System.Collections.Generic.Dictionary prefix; the fix would not help there.

### BUG-62 · Snapshot: the class at which the instance or memory budget runs out is sent partly captured without its `truncated` marker

- **位置**：`dll/src/shared/ExportAPI.cpp:1237`　**分區**：exportapi-il2cpp#3　**查核**：traced
- **情境**：The 50,000-instance budget runs out in the middle of class Bullet, so snapshot 2 holds 312 of its instances while snapshot 1 holds 4,000. The class shortlist shows 4000 / 312 with a high variation and no 'not captured' mark, while the classes after it are marked. The user reads the drop as a change in the game.
- **依據**：`truncated` is set only when a budget flag was already up on entry to the class (IL2CPP ExportAPI.cpp:1084-1092, Mono 4385-4393). countBudgetHit and memBudgetHit are raised inside the instance loop, which just breaks (IL2CPP 1231-1237, Mono 4526-4532). The class is then emitted with whatever was decoded and no marker. ClassShortlistEngine.cs:204-211 uses c.Truncated as its only per-class sign of a cut and still adds c.Instances.Count to PerSnap, which feeds Cv and StdDev. pipe-protocol.md says a class the budget cut has `truncated` and neither `schema` nor `instances`, which is false for this class. No decision about it is recorded.
- **修法**：After the instance loop, if it stopped because of a budget, set classEntry["truncated"] to "memory_budget" or "instance_budget" in both backends and keep the decoded instances. Update the sentence in pipe-protocol.md and check that UI readers accept `truncated` together with `instances`.
- **查核修正**：There is also a worse variant. When the instance budget runs out exactly at the end of one class, the flag is still down, so the next class enters the loop, breaks at once, and is sent with zero instances and no marker. It looks as if it had no instances at all. The impact is at most one class per capture and the status line shows a general PARTIAL warning, so low is right. The fix (set `truncated` after the loop when a budget stopped it, keep the instances, correct pipe-protocol.md) is fine; ClassShortlistEngine already handles an entry that has both.

### BUG-63 · A hit inside a struct array element no longer names the struct member ("[3]" instead of "[3].count_")

- **位置**：`dll/src/il2cpp/IL2CPPAddressFinder.cpp:1326`　**分區**：il2cpp-backend#2　**查核**：traced
- **情境**：IL2CPP game with List<ItemInfo> where ItemInfo is a struct { int id_; int count_; }. Value Search for a count finds the address inside _items and shows field '[3]', type 'ItemInfo', kind 'array-interior'. The user cannot tell which member matched; with several int members in the struct all such rows look alike. Inline struct fields of a class do show the member ('_position.y').
- **依據**：ResolveInstanceLookup's array branch (IL2CPPAddressFinder.cpp:1299-1342) sets only "[idx]", kind array-interior and the element type. It never calls NameValueStructMember, while ResolveArrayElementSafe (1107-1112) does. WhatIsAt (1453-1477) and WhatIsAtAcceptingArrays (1543-1559) send any klass recognised by ClassifyDynamicKlass, which includes DynamicKlassKind::Array, to ResolveInstanceLookup first. The member-naming path is therefore reached only when that recognition fails. The header contract at IL2CPPAddressFinder.h:121 and docs/archive/plan-batches-2026-06-to-2026-11.md:218 promise ElementType[idx].member. scanFieldValue copies lookup.field.name and kind straight into the row. The Mono branch (MonoAddressFinder.cpp:800-840) has the same gap. The runtime test (il2cpp_runtime_test.cpp:425-440) checks only scalarTypes for array hits, so nothing asserts the bare "[idx]" name.
- **修法**：In the array branch of ResolveInstanceLookup, when elemIsValueType and interior > 0, call NameValueStructMember(elemClass, interior, "[" + idx + "].", dataOff + idx * elemSize, out.field) as ResolveArrayElementSafe does, keeping declaredIn = 'len= idx='. Do the same in the Mono twin.
- **查核修正**：The address and fieldOffset are still correct; only the member label is lost. An unguarded call would also rename hits inside primitive elements ("[3].m_value"), so limit it to non-primitive, non-enum structs. A hit on the first member (interior == 0) stays "[3]" in both paths, because NameValueStructMember returns early for interior <= 0. Mono never had member naming for arrays (audit-2026-11-23-findings.md:405), so there it is a missing feature, not a regression.

### BUG-64 · Instance-field xref decodes past a small method when identical methods share one address

- **位置**：`dll/src/il2cpp/IL2CPPFieldXref.cpp:897`　**分區**：il2cpp-backend#3　**查核**：executed
- **情境**：A class has an auto-property setter for a 12-byte struct (movsd xmm0,[rdx]; movsd [rcx+d8],xmm0; mov eax,[rdx+8]; mov [rcx+d8],eax; ret = 16 bytes), folded with identical setters of other classes. 'Find references' on a field at some offset lists the setter as a reader or writer although the matching instruction is in the next, unrelated function. The user gets a wrong method name and instruction address.
- **依據**：IL2CPPFieldXref.cpp:895-898 looks only at methodIndex[mi+1] and skips the clamp when that address equals methodStart. BuildMethodIndex does not dedupe addresses. I built the method index for Assembly-CSharp from three sample runtimes started outside the game, applied the same bounds and decoded linearly with capstone, stopping at 0xCC as the Rust kernel does. Folding is common: 22110 methods share 14490 addresses in SaGa Frontier Remastered, and 50047 share 29228 in FINAL FANTASY VI PR. Decoding ran past the next method's start for 47, 17 and 8 entries (SaGa Frontier, FF VI, Utawarerumono). In 2, 9 and 2 of those it produced a false access to one of the class's own fields. Example: FF VI HitChecker.set_DragStartPosition at RVA 0x573000 is exactly 16 bytes ending in ret. The next function at 0x573010, 'movss [rcx+0x44], xmm1', would be reported as a write of fingerId by that setter.
- **修法**：Look ahead to the first strictly greater address (std::upper_bound on the sorted index, or advance j while methodIndex[j].address == methodStart) and clamp to it. Optionally also stop a range without unwind data at the first ret that no earlier branch jumps past.
- **查核修正**：The failure is real but rare: about 13 wrong entries in some 98,000 methods, and rows are already labelled "heuristic". The harness reimplemented the C++ range logic in Python; the shipped DLL was not run. Clamping to the first strictly greater address (upper_bound) removes every case found.

### BUG-65 · Class reference diagnostic reports heapCapHit = false although the heap list was cut

- **位置**：`dll/src/il2cpp/IL2CPPClassReferenceDiagnostic.cpp:359`　**分區**：il2cpp-backend#4　**查核**：traced
- **情境**：Run the class reference diagnostic with a heap limit of N on a class whose Nth pointer slot is the last one in its memory region, with more slots in later regions. The reply has exactly N heap slots and heapCapHit = false, so the list reads as complete when it is not.
- **依據**：ScanRangeForPointer sets outCapHit only when it meets a match while the list already holds 'limit' entries (IL2CPPClassReferenceDiagnostic.cpp:186-189). The heap loop skips a pointer whose list is full (size() < heapSlotLimitPerPointer at 332, 341 and 351) and breaks when all lists are full (360-366), without touching heapCapHit (359). If the Nth match is the last one in its region, later regions are never searched for that pointer and the flag stays false. ExportAPI.cpp:7621 sends it as is, and no document describes another meaning.
- **修法**：When a list is already full at the start of a region, set heapCapHit = true ('not searched further') before skipping, and set it in the 'all caps reached' break when regions remain.
- **查核修正**：Setting the flag when a region is skipped would mean 'not searched further', not 'more exist'. tools/Test-DiagnoseClassRefs.ps1:159 and 175 print 'cap hit - more exist', so that text needs changing too. This is a diagnostic command only, and the UI does not use the flag.

### BUG-66 · callMethod: a System.String method that returns null is reported as the text "0x0000000000000000"

- **位置**：`dll/src/mono/MonoMethodInvoker.cpp:582`　**分區**：mono-backend#1　**查核**：traced
- **情境**：The user calls a string getter that currently returns null (for example an unset get_PlayerName()) from the Method Call window or callUnityMethod. The result shows the 18-character text 0x0000000000000000 as the string value, and a Lua script that tests `r.returnValue == nil` takes it for real text.
- **依據**：ClassifyReturnObject tests boxedIsNull before the type name (MethodInvokeValidation.h:397-399), so a null System.String becomes NullReference. DecodeReturnValue maps that to Kind::Address with u64 = 0 (MonoMethodInvoker.cpp:582-585), and the handler sends formatHex(0) while returnType stays "System.String" (ExportAPI.cpp, Kind::Address case). The IL2CPP path is the same (IL2CPPMethodInvoker.cpp:650). docs/lua-invoke.md and docs/pipe-protocol.md tell clients to switch on returnType and say a System.String value is the decoded text. MethodCallViewModel.FormatJsonValue (697) prints a JSON string as is, and unity_invoke.lua prettyPrint uses tostring(rv). The unit test at dll_core_test.cpp:2556 asserts NullReference only for UnityEngine.Transform, so a null string is neither tested nor recorded as intended.
- **修法**：When returnType is System.String and the object is null, emit JSON null. For example, add a ReturnDecodeAction::NullString, or have the handler map an Address of 0 to nullptr when typeName is System.String. Do it in both backends and add the null case to the two return-value tables.
- **查核修正**：The value is distinguishable in practice, since it is always the same zero-address text. Keep "0x0" for other reference types, because callers parse it as an address; change only the System.String case to JSON null.

### BUG-67 · callMethod: a returned string longer than 65536 characters, or one that cannot be read, comes back as "" with ok:true

- **位置**：`dll/src/mono/MonoMethodInvoker.cpp:592`　**分區**：mono-backend#2　**查核**：traced
- **情境**：The user calls a static or instance method that returns a large text, such as a save-game serializer returning JSON of more than 64K characters, or TextAsset.get_text on a big data file. The reply is ok:true with returnValue "", so the user concludes that the method returned an empty string.
- **依據**：DecodeManagedString returns {} for len > 65536 and for unreadable characters (MonoExceptionText.cpp:65-71; IL2CPPMethodInvoker.cpp:458-464), the same value as for a real empty string. The String case sets Kind::String regardless (MonoMethodInvoker.cpp:589-593). The handler then sends returnValue = "" with ok:true; the only note it adds is for Kind::Unsupported, and the object address in u64 is never sent. The shared field reader reports the same case as string_error "implausible length" (ManagedString.h:119-160, documented at pipe-protocol.md:780). The limit for callMethod is not documented in lua-invoke.md or pipe-protocol.md.
- **修法**：Let the decoder report failure and length, for example by reusing ManagedString::ReadManagedString or returning an optional. On BadLength or CharsUnreadable, send returnValue null plus a note that holds the length and the object address, or raise the limit for callMethod and mark truncation.
- **查核修正**：The realistic trigger is a string of more than 65536 UTF-16 units. An unreadable string straight after the call is very unlikely.

### BUG-68 · callMethod: a float or double return of Infinity or NaN is shown as null

- **位置**：`dll/src/mono/MonoMethodInvoker.cpp:524`　**分區**：mono-backend#3（同 lua-bridge#5）　**查核**：traced
- **情境**：The user calls UnityEngine.AI.NavMeshAgent.get_remainingDistance, which returns Infinity while the path is not known, or any game method that returns Mathf.Infinity. The Method Call window shows "(null)" with status OK, and Lua gets returnValue = nil, as if the method returned nothing.
- **依據**：DecodePrimitiveUnbox stores the float unchecked (MonoMethodInvoker.cpp:522-533), the handler assigns returnValue = cr.ret.f, and PipeServer.cpp serialises with nlohmann dump. docs/pipe-protocol.md:1984-1988 itself states that nlohmann silently coerces Infinity and NaN to null, which is why metadata defaults got value_kind. The callMethod reply carries no such marker, and both return tables promise a float. MethodCallViewModel.FormatJsonValue shows Null as "(null)". Arguments already accept "NaN" / "Infinity" / "-Infinity" (lua-invoke.md:116), so only the return direction loses the value.
- **修法**：In the callMethod handlers of both backends, send the strings "NaN" / "Infinity" / "-Infinity" (the tags that arguments already use) for non-finite results, or add a returnValueKind field, and document it.
- **查核修正**：returnType still says System.Single or System.Double, so a careful client can tell that the value was non-finite, but not which one. This is the same defect as lua-bridge#5; count it once. If string tags are sent, GameTweaksService.cs:71 is safe because it checks for a Number.

### BUG-69 · Mono: game_build_id does not change when the game is patched, so the cross-build warnings and the stale marker never appear

- **位置**：`dll/src/shared/ExportAPI.cpp:1888`　**分區**：shared-runtime-proxy#1（同 exportapi-shared#4）　**查核**：traced
- **情境**：Mono game: save a snapshot, let the store install a patch that replaces Assembly-CSharp.dll but keeps the same Unity runtime, start the game and take another snapshot. Diff, SPC query or Class Pivot across the two shows the blue 'Cross-session' banner (the pivot text says this is exactly what the tab is for) instead of the yellow 'Cross-build ... offsets may have shifted between game versions', and the old snapshot is not marked stale. The user is not told that the two snapshots come from different game versions.
- **依據**：Same code path as exportapi-shared#4: ExportAPI.cpp:1888-1889 hashes only the Mono runtime DLL, and SnapshotSession.cpp:116-151 uses only that file's path, size and write time. Saved snapshots from before and after a patch of Assembly-CSharp.dll therefore share one id and one DB. ClassifySessionMode returns CrossSession, IsStale stays false, and the SPC and Pivot banners pick the cross-session text. The FNV key composition is a recorded decision (plan-archive-phases-29-30.md:96), but the missing warning is not, and it contradicts pipe-protocol.md:284 and the cross-build row in the same archived plan.
- **修法**：Keep game_build_id as the DB and bookmark key, because changing it would orphan existing Mono databases and bookmarks. Add a separate content fingerprint, for example size and mtime of Managed\Assembly-CSharp.dll on Mono and of GameAssembly.dll on IL2CPP, store it per snapshot, and use it for ClassifySessionMode and the SPC / Pivot banners. If the current behaviour is intended, correct docs/pipe-protocol.md:284 instead.
- **查核修正**：Duplicate of exportapi-shared#4; keep this one, because its fix (a separate per-snapshot fingerprint, with the DB key left alone) is the sound one. The IL2CPP comparison is overstated. When the id changes there, the UI opens a different DB file and drops the saved snapshots of the old id, so the cross-build banner appears only for unsaved snapshots kept in memory. Snapshots are also cross-session in this scenario, so a diff still hides instance fields by default; only the offset warning is missing.

### BUG-70 · Inject-Dll.ps1 fails with a parameter-binding error when no x64 DLL is built, which also blocks a 32-bit target whose x86 build is present

- **位置**：`tools/Inject-Dll.ps1:68`　**分區**：shared-runtime-proxy#2　**查核**：executed
- **情境**：(1) Fresh clone with nothing built: `.\tools\Inject-Dll.ps1 -Target game` prints a null/empty Path binding error instead of 'DLL not found ... Build first'. (2) Only the x86 DLL and inject-x86.exe are built, and the target is a 32-bit Mono game: the script stops with the same error although every file it needs is in dist\x86.
- **依據**：tools/Inject-Dll.ps1 picks $DllPath from five candidates, none under dist\x86, and then runs `if (-not (Test-Path $DllPath))`. I ran the same pattern in PowerShell 7.7.1 ([string] parameter, no candidate found, ErrorActionPreference Stop): Test-Path threw ArgumentNullException 'Value cannot be null' and the script's own 'DLL not found ... Build first' throw was not reached. The process lookup, the WOW64 check and the routing to dist\x86\Discrete-Mono.dll all come later in the file, so an x86-only build stops here too. I did not run the script itself.
- **修法**：Resolve the process and its bitness first, then search for the DLL of that bitness. Guard the check with `if (-not $DllPath -or -not (Test-Path $DllPath))` and name the searched locations in the message.
- **查核修正**：Passing -DllPath or -BuildDir avoids it. Guarding the check alone fixes only the message; the 32-bit case also needs the target's bitness resolved before the DLL search, as the fix sketch says.

### BUG-71 · build.cmd /? is never recognised; after another argument it repeats that argument and starts the build (with `clean`, it wipes dist\ and build\)

- **位置**：`build.cmd:44`　**分區**：metadata-cli-build#1　**查核**：executed
- **情境**：`.\build.cmd clean /?` (the user wants help on the clean option) deletes dist\ and build\ and starts a full build. `.\build.cmd dll /?` starts a DLL build. Plain `.\build.cmd /?`, the documented way to list the targets, prints "ERROR: Unknown argument '/?'" and takes the exit /b 1 path.
- **依據**：build.cmd:44 uses a plain FOR over ("%ARG%"); '?' is a wildcard, nothing matches, the body is skipped and UPPER keeps its old value. I ran a scratch copy (CRLF, powershell line replaced by echo). `/?` printed "ERROR: Unknown argument '/?'" plus the usage text. `clean /?` reached :run with clean=-Clean target=All. `dll /?` reached :run with target=DLL. `--help` worked. No later guard exists: build.ps1:477-482 removes build/ and dist/ when -Clean is set. CLAUDE.md:42, README.md:79 and the build.cmd header all document `/?`. Nothing records the behaviour as intended.
- **修法**：Replace the FOR with `set "UPPER=%ARG%"` (or `set "UPPER=%~1"`) before `call :to_upper UPPER`. Or test `if "%~1"=="/?" goto :usage` first.
- **查核修正**：Severity is overstated. Plain `/?`, the documented use, still prints the full usage; only a false ERROR line and the exit-1 path are wrong. The wipe needs the unusual `clean /?`, and it removes only git-ignored, rebuildable output. The proposed fix `set "UPPER=%ARG%"` works: in the scratch copy both `/?` and `clean /?` then printed the usage with exit code 0.

### BUG-72 · A `_Data` directory spec with a trailing backslash, or `.`, does not find GameAssembly.dll

- **位置**：`tools/metadata-cli/PathResolver.cpp:135`　**分區**：metadata-cli-build#3　**查核**：executed
- **情境**：PowerShell tab completion can leave a trailing backslash on a directory. `metadata-cli pe-info D:\Games\X\X_Data\` (also registration / code-modules) then fails with "could not locate GameAssembly.dll", and `resolve` reports that the game has no GameAssembly.dll although it is one folder up.
- **依據**：PathResolver.cpp:569-570 passes the raw spec on. NormalizeToGameRoot (132-142) breaks when filename() is empty or '.', and ProbeGameAssemblyAt only tries <root>\GameAssembly.dll. I ran dist/metadata-cli.exe on the SaGa Frontier Remastered sample. `resolve ...\SaGa Frontier Remastered_Data` finds both files. The same path with a trailing '\' or '/', `.` or `.\` run from inside _Data, and `il2cpp_data\` all give game_assembly:null. `pe-info ..._Data\` exits 1 with "could not locate GameAssembly.dll". docs/metadata-cli.md:110-113 promises these folders are climbed out of.
- **修法**：Normalise the spec before probing: in Resolve's IsDir branch pass Absolute(spec), as ResolvePair does, and strip a trailing separator in NormalizeToGameRoot (if filename() is empty, use parent_path()).
- **查核修正**：The impact is limited to commands that resolve GameAssembly.dll directly (resolve, pe-info, registration, code-modules). `type ..._Data\` still found the binary and printed offsets, `symbols` is unaffected (ResolvePair makes the path absolute at line 610), and a trailing backslash on the game root itself works.

### BUG-73 · Capture-DotnetDump: the "largest types" list leaves out every type with 1,000 or more instances

- **位置**：`tools/Capture-DotnetDump.ps1:94`　**分區**：metadata-cli-build#4　**查核**：documented_api
- **情境**：The user profiles a multi-GB DiscreteUI heap with `Capture-DotnetDump.ps1 -Label baseline`. "Largest 60 types by TotalSize" lists only types with fewer than 1,000 instances. System.String, SnapshotFieldValue and the like, which hold the memory, are missing from it. Only the separate suspects list and the saved file show them.
- **依據**：tools/Capture-DotnetDump.ps1:94 requires `\s+\d+\s+\d+` after the MT. In dotnet/diagnostics main, DumpHeapService.cs builds the statistics table as MT, Count (ColumnKind.Integer), TotalSize (ColumnKind.ByteCount), Class Name. ByteCount uses the Integer column, and Formats.Integer is new("n0"), so both numbers have group separators. I ran the script's regex on sample rows in that format: the row with count 1,234,567 was dropped, while rows with counts 999 and 12 were kept. With any small-count row present, statRows is not empty, so the verbatim fallback at lines 98-101 does not run.
- **修法**：Allow separators in the numbers: `^\s*[0-9a-fA-F`]{6,}\s+[\d,.]+\s+[\d,.]+\s`.
- **查核修正**：Checked against the current upstream source and synthetic rows, not a real dotnet-dump run, because the tool is not installed here. The full histogram file and the suspects section are unaffected, so the data is not lost. The proposed regex kept all three sample rows; a culture that groups with a space or non-breaking space would still miss.

### BUG-74 · `build il2cpp` also builds the x86 Mono DLL, overwrites dist\x86, and fails when that leg fails

- **位置**：`build.ps1:598`　**分區**：metadata-cli-build#5　**查核**：traced
- **情境**：A developer with unfinished Mono changes runs `.\build.cmd il2cpp`. The IL2CPP DLL builds, but the run ends FAILED because the x86 Mono leg does not compile. If it does compile, dist\x86\Discrete-Mono.dll is replaced by a build that was not asked for while dist\Discrete-Mono.dll stays old, so the two Mono DLLs in dist no longer match.
- **依據**：build.cmd:54 and :94 pass -Target DLL -Backend IL2CPP with no -Arch, and $Arch defaults to 'Both' in build.ps1. In Build-Dll's Both branch, $childArgs holds -Target, -Mode, -Arch x86 and the -No* switches but no -Backend, so the child uses its own default. Its IL2CPP skip ("Skipping x86 build: IL2CPP has no 32-bit targets") is therefore never taken and it falls through to 'Mono'. The x86 Mono build runs, is copied to dist\x86, and its exit code is ANDed into the result. The usage text says "IL2CPP DLL only".
- **修法**：Add '-Backend', $Backend to $childArgs, or skip the child when $Backend -eq 'IL2CPP'.
- **查核修正**：One comment in Build-Dll is ambiguous: "we silently restrict the x86 leg to Mono. The user's selected Backend still drives the x64 leg" could be read as intending an x86 Mono leg always. The explicit skip for IL2CPP and the usage text contradict that reading, and no document records it as a decision. The cost is extra build time and a possible unrelated failure. No build was run.

### BUG-75 · Offline symbol labels are not unique across assemblies, so the .idc gives the same name to several addresses

- **位置**：`tools/metadata-cli/SymbolPipeline.cpp:41`　**分區**：metadata-cli-build#6　**查核**：executed
- **情境**：The user runs `metadata-cli symbols "Songs of Silence" out` and loads out.idc in IDA. Every repeat of an already used label is rejected, and a couple of hundred functions keep their sub_... name. In the .dd64 and Ghidra files the same label points at up to 86 different functions.
- **依據**：BuildMethodLabel (SymbolPipeline.cpp:41-53) uses namespace, class, method and token without the image, and tokens repeat between images. RenderIda emits one MakeName per row with that label. I ran `symbols` with dist/metadata-cli.exe. Songs of Silence: 32 labels occur on more than one row, and 16 of them name more than one address, the worst being UnitySourceGeneratedAssemblyMonoScriptTypes_v1__Get_t06000001 at 86 addresses. SaGa Frontier 2: 3 repeated labels, 1 with two addresses. docs/metadata-cli.md says the token suffix "still guarantees uniqueness", which is false across assemblies.
- **修法**：Count labels while rendering and append the sanitised image name (or the RVA) to the ones that occur more than once.
- **查核修正**：The impact is overstated. Half of the 32 labels repeat at a single shared (folded) address, which is harmless; for example EmbeddedAttribute's .ctor x30 is not among the multi-address ones listed. Simulating IDA's unique-name rule on the .idc leaves 113 of 147,417 addresses unnamed in Songs of Silence and 0 in SaGa Frontier 2, not a couple of hundred. The ones affected are mostly compiler-generated. SymbolPipeline.h claims uniqueness only "across overloads", which is true; only the doc overclaims. IDA's rejection of a repeated name was not tested.

### BUG-76 · build.cmd prints half of the "No arguments" hint on every run

- **位置**：`build.cmd:81`　**分區**：metadata-cli-build#7　**查核**：executed
- **情境**：`.\build.cmd publish` prints a stray list of build options without its heading under "Log:", as if the arguments had not been understood.
- **依據**：build.cmd:81 has an unescaped ')' in `DLLs only (both backends)` inside the IF block that starts at line 78, so cmd closes the block there and lines 82-88 always run. In the scratch copy, `publish`, `clean` and `dll /?` all printed the list from "build mono" to "build --help" under the Log line although HAS_ARGS=1.
- **修法**：Escape the parentheses in that line: `^(both backends^)`.
- **查核修正**：Cosmetic only. The fix `^(both backends^)` on line 81 was tested in scratch and removes the stray list.

### BUG-77 · Steam lookup ignores manifest-less game folders after the first 256 folders of a library

- **位置**：`tools/metadata-cli/PathResolver.cpp:450`　**分區**：metadata-cli-build#8　**查核**：traced
- **情境**：In a library whose common\ holds more than 256 folders, a manually copied game that sorts late (for example `Zero Game`) is missing from `steam-vdf` / `steam-games`, and `metadata-cli info "Zero Game"` answers "no Steam game matched".
- **依據**：EnumerateSteamGames (PathResolver.cpp:450-454) gets manifest-less folders only from ChildDirs(common). ChildDirs (94-108) stops at kMaxChildDirs = 256 directories with no notice, and folders that have a manifest are filtered out only afterwards, so they use up the limit. MatchSteamGame has no other source for such folders. docs/metadata-cli.md says they "are still listed and still matchable". The comment above the constant says common\ can hold hundreds of entries and that the cap is only for pathological specs, so the truncation is not intended.
- **修法**：Give ChildDirs a limit parameter and call it without a limit (or with a much higher one) for steamapps\common.
- **查核修正**：A rare case: it needs more than 256 folders in one library's common\ and a manually copied game that is enumerated after the 256th. Games with an appmanifest are never affected, and passing the install path works around it. Not reproduced, because no library here is that large.

### BUG-78 · registerMethodOverloads overwrites one overload's symbol with another when two overloads have the same humanSuffix

- **位置**：`scripts/unity_symbols.lua:691`　**分區**：lua-bridge#2　**查核**：executed
- **情境**：registerMethodOverloads('UnityEngine.CoreModule','UnityEngine','Vector4','op_Implicit'): the operators Vector4->Vector3 and Vector4->Vector2 both take (Vector4), so both become `...m_op_Implicit__Vector4`. The function reports all overloads registered, but one address is lost and the symbol points at the other operator.
- **依據**：Executed: two compiled matches with humanSuffix Vector4 both call registerSymbol('...m_op_Implicit__Vector4'), with 0x1000 then 0x2000, and the function returns 2. unity_symbols.lua:682-695 has no collision check. MakeHumanSuffix takes parameter types only (MethodSignatureFormat.h), so conversion operators that differ only in return type always collide; the C++ test also locks 'System.Single[,]' to 'floatArr', the same as a vector array. The UI twin MakeSymbolName (AobAaScriptGenerator.cs ~372-387) adds _2, _3. Audit item B-L10 fixed some collisions inside the formatter, not the remaining ones.
- **修法**：Keep a `used` set inside the loop (case-insensitive, like the UI). On a collision with a different address, append `_2`, `_3`, and so on.
- **查核修正**：sigFilter cannot separate the op_Implicit pair either, because both have the same parameter signature. A fix should also make the suffix order stable or log the return type, otherwise the user cannot tell which operator _2 is. The surviving address depends on CE's duplicate handling, which was not verified.

### BUG-79 · A failed JIT request (nil address) registers a symbol with no address and then throws a Lua format error

- **位置**：`scripts/mono_registersymbol_helpers.lua:639`　**分區**：lua-bridge#3　**查核**：executed
- **情境**：The game is paused or busy while a table calls mono_registerSymbol or discrete_mono_registerSymbol, and the user presses Cancel in CE's 'mono operation is taking longer than expected' dialog (or the game closes). The script dies with "bad argument #3 to 'format'" instead of 'could not compile', does not return the documented false, and leaves a bogus symbol registered.
- **依據**：Executed with mono_compile_method returning nil: mono_registerSymbol, mono_registerSymbolBySignatureMatch and discrete_mono_registerSymbol each call registerSymbol('s', nil) and then raise "bad argument #3 to 'format' (number expected, got nil)" (mono_registersymbol_helpers.lua:181, 260, 646). CE's mono_compile_method does return nil when its pcall body fails (monoscript.lua, function mono_compile_method), and OnTimeout / OnError raise inside that pcall (monoscript.lua ~509-522). The three functions test only addr == 0. _discrete_register_unique checks type(addr) == 'number', so the Ex path is safe.
- **修法**：In all three functions use `if type(addr) ~= 'number' or addr == 0 then eprint(...); return false end` before registerSymbol.
- **查核修正**：The window is narrow: the pipe must fail exactly at the compile call, because an earlier failure makes mono_findMethod return nil, which is handled. What CE's registerSymbol does with a nil address (a symbol at 0, or none) was not verified, so 'leaves a bogus symbol registered' is an assumption. The failure is still loud; only the message and the false return are wrong.

### BUG-80 · A pipe-level error is shown as 'table: 0x...' by registerClassSymbols and registerMethodOverloads

- **位置**：`scripts/unity_symbols.lua:545`　**分區**：lua-bridge#4　**查核**：executed
- **情境**：The game has an older injected DLL without findMethodInstances, or the handler throws. The user sees 'ERROR findMethodInstances failed: table: 000001F2...' and the actual reason ('unknown cmd: findMethodInstances' or the exception text) is lost.
- **依據**：Executed with the reply {error:{code:-32601,message:'unknown cmd: x'}}: registerMethodOverloads prints 'findMethodInstances failed: table: 0000...', registerClassSymbols prints 'getClassInfo failed: table: 0000...', and registerMethodSymbol prints 'unknown cmd: x' correctly. PipeServer.cpp BuildError always sends an object, for an unknown command and for a handler exception. rpc() returns the parsed reply without unwrapping it.
- **修法**：Move the unwrapping from registerMethodSymbol into a small local errText(resp) helper and use it in all three functions.
- **查核修正**：Only top-level errors are affected. Ordinary failures such as 'class not found' arrive as the string result.error and print correctly, so this needs an older DLL or a handler that throws.

### BUG-81 · Install-CEScripts: the elevated relaunch does not quote the script path

- **位置**：`tools/Install-CEScripts.ps1:186`　**分區**：lua-bridge#6　**查核**：documented_api
- **情境**：The repository is in a folder with a space, e.g. C:\My Projects\discrete. `build.cmd deploy` asks for admin, the elevated powershell.exe gets `-File C:\My Projects\...`, reports that the file does not exist and exits. Nothing is copied, and the calling script then runs `exit 0` (line 194), so the deploy is reported as successful.
- **依據**：Install-CEScripts.ps1:186 passes $PSCommandPath unquoted while line 187 quotes $cePath by hand. Microsoft's Start-Process reference (Example 7) says a value with a space must carry its own escaped quotes, also in the array form, so a repository path with a space is split at -File. Line 194 then exits 0 and Invoke-Deploy (build.ps1:1116) reports success. The trailing-backslash variant is also real: I ran Resolve-Path on 'C:\Program Files\Cheat Engine\' and it keeps the trailing backslash, so line 187 builds "...Cheat Engine\" and the \" escapes the closing quote.
- **修法**：Use "`"$PSCommandPath`"" for -File, and trim a trailing backslash from $cePath before quoting it.
- **查核修正**：Not executed end to end: a scratch test that launched a child PowerShell was blocked, so the child's exact message is unverified. The trailing-backslash case applies to -CePath and also to the CE_PATH environment variable. It needs a non-writable CE folder plus a repository path with a space or such a CE path.

### BUG-82 · Install-CEScripts reports success whatever the elevated copy did

- **位置**：`tools/Install-CEScripts.ps1:194`　**分區**：lua-bridge#7　**查核**：traced
- **情境**：A game still has <CE>\discrete\Discrete-Mono.dll loaded, so Copy-Item in the elevated window fails with a sharing violation. That window shows the error, but `build.cmd deploy` returns success and CE keeps the old DLL. In the other direction, with a writable portable CE folder and a failed README conversion, a deploy that copied everything is reported as failed.
- **依據**：Install-CEScripts.ps1:193-194 discards the elevated process (no -PassThru) and always runs exit 0, and build.ps1:1115-1116 judges only by $LASTEXITCODE. A Copy-Item failure in the elevated copy (ErrorActionPreference Stop, for example a DLL still loaded in a game) therefore reports a successful deploy. The non-elevated path has no exit statement, so $LASTEXITCODE is left over from the README conversion in Copy-CompanionArtifacts; if that conversion fails, a complete deploy is reported as failed.
- **修法**：Use `$p = Start-Process ... -Wait -PassThru; exit $p.ExitCode`, make the elevated instance exit non-zero on failure, and end the normal path with `exit 0`.
- **查核修正**：The '$null when none ran' case cannot happen through build.cmd: the source gates and dotnet --version (build.ps1 ~443-462) always run a native program first and leave 0. The false failure therefore needs pwsh present and the conversion exiting non-zero. A declined UAC prompt is handled, since Start-Process throws. The elevated window does show the copy error. The fix must also drop -NoExit: with it, ExitCode is that of the interactive session, not of the script.

### BUG-83 · Install-CEScripts: 'press Enter to close' does not close the elevated window, and the calling deploy keeps waiting

- **位置**：`tools/Install-CEScripts.ps1:184`　**分區**：lua-bridge#8　**查核**：documented_api
- **情境**：The user runs `build.cmd deploy` with CE in Program Files, accepts UAC and presses Enter as told. The window stays open at a PS prompt, and the original build console hangs until the user types `exit` or closes the window by hand.
- **依據**：Line 184 passes -NoExit, documented as 'Doesn't exit after running startup commands'. Lines 224-227 end with Read-Host and no exit, so pressing Enter leaves an interactive prompt open. Line 193 uses -Wait, which waits for the process to exit, so the build console stays blocked until the user types exit or closes the window. Nothing else in the script ends the elevated session.
- **修法**：Call `exit` after Read-Host when $IsElevatedRelaunch is set, or drop -NoExit and wrap the body in try/catch with a Read-Host in both paths.
- **查核修正**：Not executed: launching the child PowerShell was blocked, so this rests on the documented behaviour. -NoExit does serve a purpose, keeping the window open when the copy throws, so the fix must keep a pause on the error path (try/catch with Read-Host, then exit with a code) and not only remove the switch.

### BUG-84 · Install-CEScripts never deploys the 32-bit Mono DLL that the scripts look for in CE\discrete\x86

- **位置**：`tools/Install-CEScripts.ps1:103`　**分區**：lua-bridge#9　**查核**：traced
- **情境**：A developer runs `build.cmd deploy`, opens a 32-bit Mono game (e.g. Kingdom: Classic) in CE and runs the dofile line the installer printed. unity_dump.lua reports 'The Discrete backend DLL for this game was not found' unless DiscreteUI has been run on the machine and recorded its folder.
- **依據**：Install-CEScripts.ps1:103 lists only Discrete-Mono.dll and Discrete-IL2CPP.dll and resolves both in dist\ (122-126, 134-138); nothing touches dist\x86, although dist\x86\Discrete-Mono.dll exists after a build. For a 32-bit Mono target discrete_utils.lua:626-636 accepts only Discrete-Mono-x86.dll or x86\Discrete-Mono.dll, and the installed tree has neither. scripts/README.md Mode A lists discrete/x86/Discrete-Mono.dll as required for 32-bit Mono games. I found no record of the omission as a decision; the script comment about 'two specific backend DLLs' only explains why other dist DLLs are left out.
- **修法**：Also copy dist\x86\Discrete-Mono.dll to <CE>\discrete\x86\ when it exists, and warn when it is missing.
- **查核修正**：It is a gap in a developer convenience command, not in the release zip, which users extract with x86\ included. It fails loudly with every searched path listed, and it works if DiscreteUI has run and written dll-dir.txt for a folder that has x86\. The copy must keep the x86\ subfolder (or rename to Discrete-Mono-x86.dll), because the copy loop flattens every source to its leaf name and would overwrite the x64 DLL.

## 已推翻

- Address Lookup keeps the previous result and its actions after a failed lookup — The stated scenario does not keep the old result. For a malformed address the DLL returns json{{"error","missing/invalid 'address'"}} from the handler (ExportAPI.cpp:6674-6675 and 9977-9978; ParseAddress is noexcept and returns false). PipeServer.cpp:347 puts that inside "result", so the envelope's own Error is null and ThrowIfError at BackendAdapter.cs:915 does not fire. LookupAsync gets a WhatIsAtResult with Found=false and assigns Result = r, which replaces the old result, hides the HasResult panel and disables Inspect and Send to CE. Pipe loss is covered too: ReplacePipeForFreshConnect calls ResetPerGameTabs, which runs addressLookup.ClearCommand.
- IL2CPP dumpClassInfo, dumpIl2cppSymbols and searchSymbols attach and detach the thread once per class; the Mono twins hold one outer guard — The code observation is true: searchSymbols (7217), dumpIl2cppSymbols (7771) and dumpClassInfo (7915) open no outer guard, so each ReadClassInfo or EnumerateMethodSignatures really attaches and detaches. The claimed harm does not hold. (a) I ran 3,765 il2cpp_thread_attach/detach pairs on a worker thread in three sample runtimes: 0.06-0.09 s in total and 350-590 KB of GC heap. Only about 2,100-2,260 distinct thread pointers came back, so the objects are already being reclaimed during the loop. (b) The handler shipped in a7ae499 already had this same unguarded per-class loop, and lessons-learned 'Phase C follow-up' records that it brought SaGa Frontier 2's quit time back to about 1 s. The 60 s stall came from 3,765 separate getClassInfo RPCs. (c) All three commands are in MarkHeavyCommands, so a UI disconnect also runs a GC drain.
