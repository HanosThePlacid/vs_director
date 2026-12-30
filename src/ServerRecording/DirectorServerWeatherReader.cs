using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace VSDirector.ServerRecording;

/// <summary>Reads the weather at a player on the server, in the same terms the client recorder uses. Main thread only.</summary>
internal sealed class DirectorServerWeatherReader
{
    private readonly ICoreServerAPI sapi;
    // An own reader: the game's shared one keeps state between calls.
    private readonly WeatherDataReader? reader;

    public DirectorServerWeatherReader(ICoreServerAPI sapi)
    {
        this.sapi = sapi;
        if (sapi.ModLoader.GetModSystem<WeatherSystemServer>() is { } system) reader = new WeatherDataReader(sapi, system);
    }

    public bool TryRead(EntityPos pos, out int precipitationType, out float intensity, out float lightningRate)
    {
        precipitationType = 0; intensity = 0f; lightningRate = 0f;
        if (reader is null
            || sapi.World.BlockAccessor.GetClimateAt(pos.AsBlockPos, EnumGetClimateMode.NowValues) is not { } climate) return false;
        reader.LoadAdjacentSimsAndLerpValues(new Vec3d(pos.X, pos.Y, pos.Z), useArgValues: false);
        int nearest = (reader.LerpTopBot <= 0.5d ? 0 : 2) + (reader.LerpLeftRight <= 0.5d ? 0 : 1);
        WeatherSimulationRegion? region = reader.AdjacentSims[nearest];
        EnumPrecipitationType type = region?.GetPrecipitationType() ?? EnumPrecipitationType.Auto;
        if (type == EnumPrecipitationType.Auto)
            type = climate.Temperature < (region?.weatherData?.snowThresholdTemp ?? 4f) ? EnumPrecipitationType.Snow : EnumPrecipitationType.Rain;
        precipitationType = (int)type;
        intensity = float.IsFinite(climate.Rainfall) ? Math.Clamp(climate.Rainfall, 0f, 1f) : 0f;
        lightningRate = Math.Clamp(region?.CurWeatherEvent?.State?.NearThunderRate ?? 0f, 0f, 1f);
        return true;
    }
}
