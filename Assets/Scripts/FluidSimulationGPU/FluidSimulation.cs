using System;
using UnityEngine;

namespace FluidSimulationGPU
{
    /// <summary>
    /// Eulerian fluid simulation based on a staggered Grid
    /// </summary>
    public class FluidSimulation
    {
        FluidGridManager gridManager;
        FluidParcelsManager parcelsManager;
        Vector2 gravity = new Vector2(0, -9.81f); // m/s^2
        float fluidDensity = 1.3f;                // kg/m^2

        float ambientTemperature = 300f; // K
        float smokeDiffusionMultiplier = 0.3f;
        float smokeDecayMultiplier = 1f;
        float smokeBuoyancyMultiplier = 1f;
        float temperatureDiffusionMultiplier = 1f;
        float temperatureDecayMultiplier = 1f;
        float temperatureBuoyancyMultiplier = 1f;

        float collisionDampingFactor = 0.1f;
        float velocityDampingMultiplier = 0.9f;

        /// <summary>
        /// Simulation time step in seconds
        /// </summary>
        float timeStep => 1f / (60f * timeStepMultiplier);
        float timeStepMultiplier = 1;
        int solverIterations = 15;

        public bool CloseLeftEdge { get; set; }
        public bool CloseBottomEdge { get; set; }
        public bool CloseRightEdge { get; set; }
        public bool CloseTopEdge { get; set; }

        public float CellSize
        {
            get { return gridManager.cellSize; }
            set { gridManager.cellSize = Mathf.Max(value, 1e-4f); }
        }

        public FluidObstacle[] Obstacles { get; set; }

        /// <summary>
        /// Get the staggered Grid manager
        /// </summary>
        public FluidGridManager GridManager
        {
            get { return gridManager; }
        }

        /// <summary>
        /// Get the Parcels manager
        /// </summary>
        public FluidParcelsManager ParcelsManager
        {
            get { return parcelsManager; }
        }

        /// <summary>
        /// Get or set the Successive Over-Relaxation multiplier used for pressure
        /// calculation.
        /// </summary>
        public float SOR
        {
            get { return gridManager.sorMultiplier; }
            set { gridManager.sorMultiplier = Mathf.Clamp(value, 1.1f, 1.9f); }
        }

        /// <summary>
        /// Get or set the time step multiplier.
        /// The higher the multiplier the slower the simulation.
        /// </summary>
        public float TimeStepMultiplier
        {
            get { return timeStepMultiplier; }
            set { timeStepMultiplier = Mathf.Max(value, 1e-9f); }
        }

        /// <summary>
        /// Get or set the total number of iterations of the pressure solver.
        /// </summary>
        public int SolverIterations
        {
            get { return solverIterations; }
            set { solverIterations = Mathf.Max(value, 1); }
        }

        /// <summary>
        /// Acceleration to apply to the whole fluid [m/s^2]
        /// </summary>
        public Vector2 Gravity
        {
            get { return gravity; }
            set { gravity = value; }
        }

        /// <summary>
        /// Density of the fluid in [kg/m^2]
        /// </summary>
        public float FluidDensity
        {
            get { return fluidDensity; }
            set { fluidDensity = Mathf.Max(value, 1e-9f); }
        }

        /// <summary>
        /// Ambient temperature in °C
        /// </summary>
        public float AmbientTemperature
        {
            get { return ambientTemperature - 273.15f; }
            set { ambientTemperature = Mathf.Max(value + 273.15f, 0); }
        }
        public Vector2 InflowVelocity
        {
            get { return gridManager.inflowVelocity; }
            set { gridManager.inflowVelocity = value; }
        }
        /// <summary>
        /// Velocity damping multiplier to add energy loss
        /// </summary>
        public float VelocityDampingMultiplier
        {
            get { return velocityDampingMultiplier; }
            set { velocityDampingMultiplier = Mathf.Clamp(value, 0f, 1f); }
        }

        /// <summary>
        /// Smoke diffusion multiplier
        /// </summary>
        public float SmokeDiffusionMultiplier
        {
            get { return smokeDiffusionMultiplier; }
            set { smokeDiffusionMultiplier = Mathf.Max(value, 0); }
        }

        /// <summary>
        /// Smoke decay multiplier
        /// </summary>
        public float SmokeDecayMultiplier
        {
            get { return smokeDecayMultiplier; }
            set { smokeDecayMultiplier = Mathf.Max(value, 0); }
        }

        /// <summary>
        /// Smoke buoyancy force multiplier
        /// </summary>
        public float SmokeBuoyancyMultiplier
        {
            get { return smokeBuoyancyMultiplier; }
            set { smokeBuoyancyMultiplier = Mathf.Max(value, 0); }
        }

        /// <summary>
        /// Temperature diffusion multiplier
        /// </summary>
        public float TemperatureDiffusionMultiplier
        {
            get { return temperatureDiffusionMultiplier; }
            set { temperatureDiffusionMultiplier = Mathf.Max(value, 0); }
        }

        /// <summary>
        /// Temperature decay multiplier
        /// </summary>
        public float TemperatureDecayMultiplier
        {
            get { return temperatureDecayMultiplier; }
            set { temperatureDecayMultiplier = Mathf.Max(value, 0); }
        }

        /// <summary>
        /// Temperature buoyancy force multiplier
        /// </summary>
        public float TemperatureBuoyancyMultiplier
        {
            get { return temperatureBuoyancyMultiplier; }
            set { temperatureBuoyancyMultiplier = Mathf.Max(value, 0); }
        }

        /// <summary>
        /// Factor to control how much energy should be dissipated by the Parcels
        /// during a collision
        /// </summary>
        public float CollisionDampingFactor
        {
            get { return collisionDampingFactor; }
            set { collisionDampingFactor = Mathf.Clamp(value, 0f, 1f); }
        }

        public FluidSimulation(int gridWidth, int gridHeight, ComputeShader gridCompute, int parcelsCount,
                               ComputeShader parcelsCompute)
        {
            parcelsManager = new FluidParcelsManager(parcelsCount, parcelsCompute);
            gridManager = new FluidGridManager(gridWidth, gridHeight, gridCompute, parcelsManager);
            parcelsManager.Setup(gridManager);
            gridManager.Setup(parcelsManager);
        }

        /// <summary>
        /// Setup the simulation before actually running the step
        /// </summary>
        public void SetupStep()
        {
            UpdateGridSettings();
            UpdateParcelsSettings();
            parcelsManager.UpdateRuntimeBindings(gridManager);
        }

        /// <summary>
        /// Run a single step of the fluid simulation
        /// </summary>
        public void RunStep()
        {
            // 1. Advect grid velocity across the entire wind tunnel
            gridManager.AdvectVelocities(timeStep);
            gridManager.ApplyForces(timeStep);
            gridManager.ApplyInflowBoundary();

            // 2. Enforce solid obstacle & solve pressure so flow deflects and sheds vortices
            gridManager.SolvePressure(solverIterations, timeStep);
            gridManager.UpdateVelocities(timeStep);
            gridManager.ApplyInflowBoundary();

            // 3. Advect smoke parcels as passive tracers and rasterize smoke density to grid
            parcelsManager.TransferGridData(gridManager);
            parcelsManager.Advect(gridManager, timeStep);
            parcelsManager.RemoveParcelsOutsideGridBounds();
            parcelsManager.AddParcelsFromSources(gridManager, timeStep);
            gridManager.TransferParcelsData(parcelsManager, timeStep);

            // // Since the fluid may be divergent it is needed to remove the divergence
            // // based on pressure differences
            // gridManager.SolvePressure(solverIterations, timeStep);
            // gridManager.UpdateVelocities(timeStep);
            //
            // parcelsManager.TransferGridData(gridManager);
            // parcelsManager.UpdateAffineState(gridManager);
            //
            // parcelsManager.Advect(gridManager, timeStep);
            // parcelsManager.RemoveParcelsOutsideGridBounds();
            // parcelsManager.AddParcelsFromSources(gridManager, timeStep);
            //
            // gridManager.TransferParcelsData(parcelsManager, timeStep);
            // gridManager.ApplyForces(timeStep);
            //
            // // DEPRECATED: Advection has been moved from the Grid to the Parcels
            // // For advection the fluid is required to be divergence free
            // // so this step is done immediately after the pressure correction
            // // gridManager.AdvectSmoke(timeStep);
            // // gridManager.AdvectVelocities(timeStep);
            //
            // // Any other step may increase the divergence of the fluid
            // // gridManager.AddSmokeFromSources(timeStep);
            // // gridManager.AddBuoyancyForce(timeStep);
        }

        public void HandleInput()
        {
            gridManager.HandleInput();
        }

        public void HandleObstacles()
        {
            gridManager.UpdateObstacles();
        }

        public void Clean()
        {
            gridManager.ReleaseTextures();
            parcelsManager.ReleaseBuffers();
        }

        void UpdateGridSettings()
        {
            gridManager.closeLeftEdge = CloseLeftEdge;
            gridManager.closeBottomEdge = CloseBottomEdge;
            gridManager.closeRightEdge = CloseRightEdge;
            gridManager.closeTopEdge = CloseTopEdge;

            gridManager.gravity = gravity;
            gridManager.density = fluidDensity;
            gridManager.ambientTemperature = ambientTemperature;
            gridManager.smokeDiffusionMultiplier = smokeDiffusionMultiplier;
            gridManager.smokeDecayMultiplier = smokeDecayMultiplier;
            gridManager.smokeBuoyancyMultiplier = smokeBuoyancyMultiplier;
            gridManager.temperatureDiffusionMultiplier = temperatureDiffusionMultiplier;
            gridManager.temperatureDecayMultiplier = temperatureDecayMultiplier;
            gridManager.temperatureBuoyancyMultiplier = temperatureBuoyancyMultiplier;
            gridManager.obstacles = Obstacles;
        }

        void UpdateParcelsSettings()
        {
            parcelsManager.CollisionDampingFactor = collisionDampingFactor;
            parcelsManager.VelocityDampingMultiplier = velocityDampingMultiplier;
        }
    }
}
