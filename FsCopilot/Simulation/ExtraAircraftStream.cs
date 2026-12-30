namespace FsCopilot.Simulation;

public static class ExtraAircraftStream
{
    // The aircraft, and the same one again whenever a file in Extras\\ was saved.
    public static IObservable<string> WithExtras(this IObservable<string> aircraft) => aircraft.CombineLatest(
        Observable.FromEvent(h => ExtraAircraft.Changed += h, h => ExtraAircraft.Changed -= h).StartWith(Unit.Default), (a, _) => a);
}
