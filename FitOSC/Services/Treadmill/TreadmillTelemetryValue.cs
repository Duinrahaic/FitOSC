using FitOSC.Pages.Components;
using FitOSC.Utilities;

namespace FitOSC.Services.Treadmill;

public class TreadmillTelemetryValue
{

    public bool Enabled { get; set; } = false;

    /// <summary>
    /// The type of treadmill measurement (e.g. Speed, Distance).
    /// </summary>
    public TreadmillTelemetryProperty TelemetryProperty { get; init; }

    /// <summary>
    /// Raw telemetryProperty value (always stored in telemetryProperty).
    /// </summary>
    public decimal Value { get; set; }

    /// <summary>
    /// Unit string in TelemetryProperty by default.
    /// </summary>
    public string MetricUnit { get; set; } = string.Empty;

    /// <summary>
    /// Unit string in Imperial if applicable.
    /// </summary>
    public string ImperialUnit { get; set; } = string.Empty;

    /// <summary>
    /// Indicates whether the value is in metric (true) or imperial (false) units.
    /// </summary>
    public bool IsMetric { get; set; } = true;

    public TreadmillTelemetryValue(TreadmillTelemetryProperty telemetryProperty, decimal value, string metricUnit, string imperialUnit = "", bool isMetric = true)
    {
        TelemetryProperty = telemetryProperty;
        Value = value;
        MetricUnit = metricUnit;
        ImperialUnit = imperialUnit;
        IsMetric = isMetric;
    }

    public decimal GetMetricValue() => TelemetryProperty == TreadmillTelemetryProperty.TotalDistance
        ? Value / 1000m // meters → kilometers
        : Value;

    public TreadmillTelemetryValue AsMetric() =>
        new(TelemetryProperty, GetMetricValue(), MetricUnit, ImperialUnit, isMetric: true);

    /// <summary>
    /// Return the value in Imperial units (converts if applicable).
    /// </summary>
    public TreadmillTelemetryValue AsImperial() =>
        new(TelemetryProperty, GetImperialValue(), MetricUnit, ImperialUnit, isMetric: false);

    public decimal GetImperialValue()
    {
        decimal converted = Value;

        switch (TelemetryProperty)
        {
            case TreadmillTelemetryProperty.InstantaneousSpeed:
            case TreadmillTelemetryProperty.AverageSpeed:
                converted = Value.ConvertKphToMph(); // km/h → mi/h
                break;
            case TreadmillTelemetryProperty.InstantaneousPace: // sec/km → sec/mile
            case TreadmillTelemetryProperty.AveragePace:
                converted = Value.ConvertMphToKph();
                break;
            case TreadmillTelemetryProperty.TotalDistance:
                converted = Value * 0.000621371m; // meters → miles
                break;
            case TreadmillTelemetryProperty.ElevationGain:
                converted = Value * 3.28084m;  // meters → feet
                break;

            // Incline (%), RampAngle (degrees), Calories, HR, MET, Time, Force, Power, Steps don't change
            default:
                break;
        }

        return Math.Round(converted, 2);
    }

    public override string ToString()
    {
        var unit = IsMetric ? MetricUnit : (!string.IsNullOrEmpty(ImperialUnit) ? ImperialUnit : MetricUnit);

        // Format pace as time signature (HH:MM:SS)
        if (TelemetryProperty == TreadmillTelemetryProperty.InstantaneousPace || TelemetryProperty == TreadmillTelemetryProperty.AveragePace)
        {
            var totalSeconds = (int)Value;
            var hours = totalSeconds / 3600;
            var minutes = (totalSeconds % 3600) / 60;
            var seconds = totalSeconds % 60;
            return $"{hours:D2}:{minutes:D2}:{seconds:D2}";
        }

        return $"{Value:0.##} {unit}";
    }
}
