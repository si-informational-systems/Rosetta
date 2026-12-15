namespace SI.Rosetta.Policies

open System

/// The stream a policy reacts to: a category stream ($ce-Reservations), a custom projection's cp- stream, or any other.
/// Its events come through a KurrentDB persistent subscription group, which Rosetta creates the first time, from the
/// stream's end: a policy reacts to the events stored once it's deployed, not to the history before it
[<AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)>]
type ReactsTo(stream: string) =
    inherit Attribute()
    member this.Stream = stream

    /// The persistent subscription group, when it isn't the policy's name. A group is where the stream's position is
    /// kept: a renamed policy that names its old group goes on from where it was, instead of from the stream's end
    member val Group: string = null with get, set

    /// Replays the group's parked events when the application starts, before the policy subscribes: deploying a fix
    /// restarts the application, so the events its bug parked are handled by the fixed handlers. Each leaves the parked
    /// events once it's handled, or parked anew, so a crash or a KurrentDB restart during the replay loses none. Once per
    /// start, not when the subscription drops and subscribes again
    member val ReplayParkedOnStart = false with get, set
