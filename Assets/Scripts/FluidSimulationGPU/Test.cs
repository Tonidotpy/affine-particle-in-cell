using System;
using UnityEngine;
using Seb.Helpers;

namespace FluidSimulationGPU
{
    [RequireComponent(typeof(FluidRendererManager))]
    public class Test : MonoBehaviour
    {
        [Header("Grid Settings")]
        public ComputeShader gridCompute;
        public Vector2Int resolution = new(50, 50);
        public float fluidDensity = 1.3f; // kg/m^2

        public bool closeLeftEdge = false;
        public bool closeBottomEdge = false;
        public bool closeRightEdge = false;
        public bool closeTopEdge = false;

        [Header("Parcels Settings")]
        public ComputeShader parcelsCompute;
        public int count = 16384;

        [Range(0f, 1f)]
        public float collisionDampingFactor = 0.1f;

        [Header("Simulation Settings")]
        public int solverIterations = 15;
        public float sor = 1.7f;
        public float timeStepMultiplier = 1f;
        public Vector2 gravity = new Vector2(0, -9.81f); // m/s^2
        public float ambientTemperature = 25f;           // °C
        public bool isSimulationPaused = false;

        [Header("Velocity Settings")]
        [Range(0f, 1f)]
        public float velocityDampingMultiplier = 0.1f;
        public float velocityMultiplier = 5f;

        [Header("Smoke Settings")]
        [Min(1)]
        public int smokeAmount = 10;
        public float smokeTemperature = 26f; // °C
        public float smokeDiffusionMultiplier = 0.3f;
        public float smokeDecayMultiplier = 1f;
        public float smokeBuoyancyMultiplier = 1f;
        public float temperatureDiffusionMultiplier = 1f;
        public float temperatureDecayMultiplier = 1f;
        public float temperatureBuoyancyMultiplier = 1f;

        [Header("Wind Tunnel Settings")]
        public Vector2 inflowVelocity = new Vector2(25f, 0f);

        FluidSimulation simulation;
        FluidRendererManager simulationRenderer;

        bool shouldRunSimulationStepOnce = false;
        bool isMouseLeftHeld = false;
        Vector2 mousePositionOld = Vector2.zero;

        float CelsiusToKelvin(float temperatureCelsius)
        {
            return Mathf.Max(0, temperatureCelsius + 273.15f);
        }

        void Start()
        {
            simulation = new FluidSimulation(resolution.x, resolution.y, gridCompute, count, parcelsCompute);
            simulationRenderer = GetComponent<FluidRendererManager>();
            simulationRenderer.SetGridToRender(simulation.GridManager);
            simulationRenderer.SetParcelsToRender(simulation.ParcelsManager);

            Camera.main.orthographicSize = resolution.y * simulationRenderer.cellSize * 0.6f;
        }

        void Update()
        {
            UpdateSimulationSettings();
            simulation.SetupStep();

            if (!isSimulationPaused || shouldRunSimulationStepOnce)
            {
                shouldRunSimulationStepOnce = false;
                simulation.RunStep();
            }
            HandleInput();
        }

        void OnDestroy()
        {
            simulation.Clean();
        }

        void UpdateSimulationSettings()
        {
            simulation.CloseLeftEdge = closeLeftEdge;
            simulation.CloseBottomEdge = closeBottomEdge;
            simulation.CloseRightEdge = closeRightEdge;
            simulation.CloseTopEdge = closeTopEdge;

            simulation.SOR = sor;
            simulation.TimeStepMultiplier = timeStepMultiplier;
            simulation.SolverIterations = solverIterations;
            simulation.Gravity = gravity;
            simulation.FluidDensity = fluidDensity;
            simulation.AmbientTemperature = ambientTemperature;
            simulation.VelocityDampingMultiplier = velocityDampingMultiplier;
            simulation.SmokeDiffusionMultiplier = smokeDiffusionMultiplier;
            simulation.SmokeDecayMultiplier = smokeDecayMultiplier;
            simulation.SmokeBuoyancyMultiplier = smokeBuoyancyMultiplier;
            simulation.TemperatureDiffusionMultiplier = temperatureDiffusionMultiplier;
            simulation.TemperatureDecayMultiplier = temperatureDecayMultiplier;
            simulation.TemperatureBuoyancyMultiplier = temperatureBuoyancyMultiplier;

            simulation.CollisionDampingFactor = collisionDampingFactor;
            simulation.InflowVelocity = inflowVelocity;

            simulation.CellSize = simulationRenderer.cellSize;
            FluidObstacle[] obstacles =
                GameObject.FindObjectsByType<FluidObstacle>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            simulation.Obstacles = obstacles;
        }

        void HandleInput()
        {
            Vector2 mousePosition = InputHelper.MousePosWorld;
            isMouseLeftHeld = InputHelper.IsMouseHeld(MouseButton.Left);
            bool isMouseRightHeld = InputHelper.IsMouseHeld(MouseButton.Right);
            float mouseScrollDelta = InputHelper.MouseScrollDelta.y;
            float mouseInputRadius = simulationRenderer.inputRadius / simulationRenderer.cellSize;

            if (InputHelper.IsKeyDownThisFrame(KeyCode.Tab))
            {
                simulationRenderer.CycleVisualizationMode(InputHelper.ShiftIsHeld);
            }
            if (Input.GetKeyDown(KeyCode.Space))
            {
                isSimulationPaused = !isSimulationPaused;
            }
            if (isSimulationPaused && Input.GetKeyDown(KeyCode.N))
            {
                shouldRunSimulationStepOnce = true;
            }
            if (Input.GetKeyDown(KeyCode.C))
            {
                simulation.GridManager.ClearVelocities();
            }

            if (isMouseLeftHeld)
            {
                Vector2Int cellCenter = simulationRenderer.WorldToCellCenter(mousePosition);
                Vector2 mouseDelta = mousePosition - mousePositionOld;
                simulation.GridManager.SetVelocityAtPosition(cellCenter, mouseInputRadius, velocityMultiplier * mouseDelta);
            }

            if (isMouseRightHeld)
            {
                Vector2Int origin = simulationRenderer.WorldToCellCenter(mousePosition);
                simulation.ParcelsManager.AddParcelsAtPosition(origin, mouseInputRadius, smokeAmount);
            }

            simulationRenderer.inputRadius = Mathf.Max(0, simulationRenderer.inputRadius + mouseScrollDelta * 0.1f);

            mousePositionOld = mousePosition;

            simulation.HandleInput();
            simulation.HandleObstacles();
            simulationRenderer.RenderInput(mousePositionOld, isMouseLeftHeld);
        }
    }
}
