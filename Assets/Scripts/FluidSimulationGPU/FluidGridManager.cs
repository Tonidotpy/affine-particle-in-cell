using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Seb.Helpers;
using System;
using static UnityEngine.Mathf;

namespace FluidSimulationGPU
{
    public class FluidGridManager
    {
        enum ComputeKernel
        {
            Init,
            ClearSmoke,
            ClearMomentum,

            P2GInit,
            P2GAccumulate,
            P2GBitonicSortStep,
            P2GUpdatePrefixSumIndices,
            P2GReduceStep,
            P2GScanStep,
            P2GTransferData,

            AdvectVelocities,
            VelocityAdvectionReadback,
            AdvectSmoke,
            SmokeAdvectionReadback,
            AddBuoyancyForce,
            PreparePressureSolver,
            RunPressureSolver,
            UpdateVelocities,
            ApplyForces,
            HandleInput,
            UpdateObstacles,
            UpdateObstacleEdges,
            UpdateSmokeSources,
            UpdateVelocitySources,
            ClearObstacles,
            EnforceSolidBoundaryConditions,
            P2GComputeVelocities,
            ApplyInflowBoundary
        }

        /// <summary>
        /// Data needed to solve the pressure equation using the Gauss-Seidel method
        /// </summary>
        public struct PressureSolverData
        {
            // flowData is made out of multiple variables compressed into a single
            // integer for optimization purposes
            //
            // The format is the following:
            //     [31     ] - flowTop: 0 if there is no flow from the top cell 1 otherwise
            //     [30     ] - flowBottom: 0 if there is no flow from the bottom cell 1 otherwise
            //     [29     ] - flowRight: 0 if there is no flow from the right cell 1 otherwise
            //     [28     ] - flowLeft: 0 if there is no flow from the top cell 1 otherwise
            //     [27 -  8] - Reserved
            //     [ 7 -  0] - flowEdgeCount: number of edges with flows different from 0
            public uint flowData;
            public float velocityTerm;
        }

        public struct P2GCenterData
        {
            public float mass;
            public uint cell;
        }

        public struct P2GEdgeData
        {
            public float mass;
            public float momentum;
            public uint cell;
        }

        ComputeShader compute;
        static readonly int[] computeKernels = (int[])Enum.GetValues(typeof(ComputeKernel));

        public readonly Vector2Int resolution = new(50, 35);
        public float cellSize = 1f;
        public bool closeLeftEdge = false;
        public bool closeBottomEdge = false;
        public bool closeRightEdge = false;
        public bool closeTopEdge = false;

        public float sorMultiplier = 1.7f;
        public Vector2 gravity = new Vector2(0, -9.81f); // m/s^2
        public float density = 1.3f;                     // kg/m^2
        public float ambientTemperature = 300f;          // K
        public float smokeDiffusionMultiplier = 1.2f;
        public float smokeDecayMultiplier = 0.05f;
        public float smokeBuoyancyMultiplier = 1f;
        public float temperatureDiffusionMultiplier = 1.2f;
        public float temperatureDecayMultiplier = 0.05f;
        public float temperatureBuoyancyMultiplier = 1f;

        public Vector2 inflowVelocity = new Vector2(20f, 0f);

        public RenderTexture debugMap;
        public RenderTexture cellType;
        public RenderTexture velocityMap;
        public RenderTexture velocityMapAdvected;
        public RenderTexture pressureMap;
        public ComputeBuffer pressureSolverData;
        public RenderTexture smokeMap;
        public RenderTexture smokeMapAdvected;
        public RenderTexture edgeMassMap;
        public RenderTexture edgeMomentumMap;

        public FluidObstacle[] obstacles;
        public ComputeBuffer obstacleData;
        public ComputeBuffer obstacleIndices;
        public ComputeBuffer obstacleVertices;
        public ComputeBuffer obstacleTriangles;

        public ComputeBuffer p2gCenterData;
        public ComputeBuffer p2gEdgeDataX;
        public ComputeBuffer p2gEdgeDataY;

        public ComputeBuffer p2gReductionStart;
        public ComputeBuffer p2gReductionEnd;

        public FluidGridManager(int width, int height, ComputeShader compute, FluidParcelsManager parcels)
        {
            resolution = new(width, height);
            this.compute = compute;

            obstacles = Array.Empty<FluidObstacle>();

            Setup(parcels);
            ComputeHelper.Dispatch(compute, width, height, ComputeKernel.Init);
            // Create and bind the obstacle buffers before the first simulation step reads them
            UpdateObstacles();
        }

        public void Setup(FluidParcelsManager parcels)
        {
            CreateTextures(parcels);
            BindTextures();
            BindSettings(parcels);
        }

        void CreateTextures(FluidParcelsManager parcels)
        {
            int area = resolution.x * resolution.y;

            ComputeHelper.CreateRenderTexture(ref debugMap, resolution.x, resolution.y, FilterMode.Point,
                                              GraphicsFormat.R32G32B32A32_SFloat);
            // BUG: Cell type render texture format uses float because integers do not
            // sample correctly inside shaders for wathever reasons
            ComputeHelper.CreateRenderTexture(ref cellType, resolution.x, resolution.y, FilterMode.Point,
                                              GraphicsFormat.R32G32B32A32_SFloat);
            ComputeHelper.CreateRenderTexture(ref velocityMap, resolution.x, resolution.y, FilterMode.Bilinear,
                                              GraphicsFormat.R32G32_SFloat);
            ComputeHelper.CreateRenderTexture(ref velocityMapAdvected, resolution.x, resolution.y, FilterMode.Bilinear,
                                              GraphicsFormat.R32G32_SFloat);
            ComputeHelper.CreateRenderTexture(ref pressureMap, resolution.x, resolution.y, FilterMode.Bilinear,
                                              GraphicsFormat.R32_SFloat);
            ComputeHelper.CreateStructuredBuffer<PressureSolverData>(ref pressureSolverData, area);
            ComputeHelper.CreateRenderTexture(ref smokeMap, resolution.x, resolution.y, FilterMode.Bilinear,
                                              GraphicsFormat.R32G32B32A32_SFloat);
            ComputeHelper.CreateRenderTexture(ref smokeMapAdvected, resolution.x, resolution.y, FilterMode.Bilinear,
                                              GraphicsFormat.R32G32B32A32_SFloat);
            ComputeHelper.CreateRenderTexture(ref edgeMassMap, resolution.x, resolution.y, FilterMode.Point,
                                              GraphicsFormat.R32G32_SFloat);
            ComputeHelper.CreateRenderTexture(ref edgeMomentumMap, resolution.x, resolution.y, FilterMode.Point,
                                              GraphicsFormat.R32G32_SFloat);

            int bufferSize = Mathf.NextPowerOfTwo(parcels.MaxCount * 4) + 1;
            ComputeHelper.CreateStructuredBuffer<P2GCenterData>(ref p2gCenterData, bufferSize);
            ComputeHelper.CreateStructuredBuffer<P2GEdgeData>(ref p2gEdgeDataX, bufferSize);
            ComputeHelper.CreateStructuredBuffer<P2GEdgeData>(ref p2gEdgeDataY, bufferSize);

            int reductionArea = (resolution.x + 4) * (resolution.y + 4);
            ComputeHelper.CreateStructuredBuffer<Vector3Int>(ref p2gReductionStart, reductionArea);
            ComputeHelper.CreateStructuredBuffer<Vector3Int>(ref p2gReductionEnd, reductionArea);
        }

        void BindTextures()
        {
            ComputeHelper.SetTexture(compute, debugMap, "debugMap", computeKernels);
            ComputeHelper.SetTexture(compute, cellType, "cellType", computeKernels);
            ComputeHelper.SetTexture(compute, velocityMap, "velocityMap", computeKernels);
            ComputeHelper.SetTexture(compute, velocityMap, "velocityMapSample", computeKernels);
            ComputeHelper.SetTexture(compute, velocityMapAdvected, "velocityMapAdvected", computeKernels);
            ComputeHelper.SetTexture(compute, pressureMap, "pressureMap", computeKernels);
            ComputeHelper.SetBuffer(compute, pressureSolverData, "pressureSolverData", computeKernels);
            ComputeHelper.SetTexture(compute, smokeMap, "smokeMap", computeKernels);
            ComputeHelper.SetTexture(compute, smokeMap, "smokeMapSample", computeKernels);
            ComputeHelper.SetTexture(compute, smokeMapAdvected, "smokeMapAdvected", computeKernels);
            ComputeHelper.SetTexture(compute, edgeMassMap, "edgeMassMap", computeKernels);
            ComputeHelper.SetTexture(compute, edgeMomentumMap, "edgeMomentumMap", computeKernels);

            ComputeHelper.SetBuffer(compute, p2gCenterData, "p2gCenterData", computeKernels);
            ComputeHelper.SetBuffer(compute, p2gEdgeDataX, "p2gEdgeDataX", computeKernels);
            ComputeHelper.SetBuffer(compute, p2gEdgeDataY, "p2gEdgeDataY", computeKernels);

            ComputeHelper.SetBuffer(compute, p2gReductionStart, "p2gReductionStart", computeKernels);
            ComputeHelper.SetBuffer(compute, p2gReductionEnd, "p2gReductionEnd", computeKernels);
        }

        void BindSettings(FluidParcelsManager parcels)
        {
            compute.SetInts("resolution", resolution.x, resolution.y);
            compute.SetInt("count", parcels.Count);
            compute.SetFloat("ambientTemperature", ambientTemperature);
            compute.SetVector("inflowVelocity", inflowVelocity);
        }

        void BitonicSort(int bufferSize)
        {
            for (int k = 2; k <= bufferSize; k <<= 1)
            {
                for (int j = k >> 1; j > 0; j >>= 1)
                {
                    compute.SetInt("bitonicMajorStepIndex", k);
                    compute.SetInt("bitonicMinorStepIndex", j);
                    ComputeHelper.Dispatch(compute, bufferSize, 1, ComputeKernel.P2GBitonicSortStep);
                }
            }
        }

        void PrefixSum(int bufferSize, int powerOfTwoBufferSize)
        {
            ComputeHelper.Dispatch(compute, bufferSize, 1, ComputeKernel.P2GUpdatePrefixSumIndices);

            for (int stride = 1; stride < powerOfTwoBufferSize; stride <<= 1)
            {
                compute.SetInt("p2gPrefixSumStride", stride);
                compute.SetBool("p2gIsLastPrefixSumStep", (stride << 1) >= powerOfTwoBufferSize);
                ComputeHelper.Dispatch(compute, powerOfTwoBufferSize, 1, ComputeKernel.P2GReduceStep);
            }
            for (int stride = powerOfTwoBufferSize >> 1; stride > 0; stride >>= 1)
            {
                compute.SetInt("p2gPrefixSumStride", stride);
                ComputeHelper.Dispatch(compute, powerOfTwoBufferSize, 1, ComputeKernel.P2GScanStep);
            }
        }

        void ClearGridData()
        {
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.ClearSmoke);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.ClearMomentum);
        }

        /// <summary>
        /// Transfer Parcels data such as mass and velocity to the staggered Grid
        /// </summary>
        /// <param name="parcels">Parcels object to transfer the data from</param>
        /// <param name="dt">Time difference between two simulation steps in seconds</param>
        public void TransferParcelsData(FluidParcelsManager parcelsManager, float dt)
        {
            int bufferSize = parcelsManager.Count * 4;
            int powerOfTwoBufferSize = Mathf.NextPowerOfTwo(bufferSize);
            int reductionArea = (resolution.x + 4) * (resolution.y + 4);

            compute.SetInt("count", parcelsManager.Count);
            compute.SetInt("p2gBufferSize", bufferSize);
            compute.SetInt("p2gPowerOfTwoBufferSize", powerOfTwoBufferSize);
            compute.SetFloat("dt", dt);
            ComputeHelper.SetBuffer(compute, parcelsManager.parcelsData, "parcelsData", computeKernels);

            ClearGridData();

            if (parcelsManager.Count <= 0)
                return;

            ComputeHelper.Dispatch(compute, Mathf.Max(powerOfTwoBufferSize, reductionArea), 1, ComputeKernel.P2GInit);

            ComputeHelper.Dispatch(compute, parcelsManager.Count, 1, ComputeKernel.P2GAccumulate);
            BitonicSort(powerOfTwoBufferSize);
            PrefixSum(bufferSize, powerOfTwoBufferSize);

            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.P2GTransferData);
            // ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.P2GComputeVelocities);
        }

        /// <summary>
        /// Advect velocities using the Semi-Lagrangian method
        /// In a Semi-Lagrangian method we can imagine a particle traveling at a
        /// certain velocity landing on the Cell borders.
        /// Since we know the final position and velocity of the "virtual particle"
        /// via interpolation we can calculate its previous position given the
        /// simulation time step
        /// </summary>
        /// <param name="dt">Time difference between two simulation steps in seconds</param>
        public void AdvectVelocities(float dt)
        {
            compute.SetFloat("dt", dt);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.AdvectVelocities);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.VelocityAdvectionReadback);
        }

        /// <summary>
        /// Advect smoke using the Semi-Lagrangian method
        /// In a Semi-Lagrangian method we can imagine a particle traveling at a
        /// certain velocity landing on the Cell center.
        /// Since we know the final position and velocity of the "virtual particle"
        /// via interpolation we can calculate its previous position given the
        /// simulation time step
        /// </summary>
        /// <param name="dt">Time difference between two simulation steps in seconds</param>
        public void AdvectSmoke(float dt)
        {
            compute.SetFloat("dt", dt);
            compute.SetFloat("smokeDiffusionMultiplier", smokeDiffusionMultiplier);
            compute.SetFloat("smokeDecayMultiplier", smokeDecayMultiplier);
            compute.SetFloat("temperatureDiffusionMultiplier", temperatureDiffusionMultiplier);
            compute.SetFloat("temperatureDecayMultiplier", temperatureDecayMultiplier);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.AdvectSmoke);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.SmokeAdvectionReadback);
        }

        /// <summary>
        /// Add smoke from smoke sources
        /// </summary>
        public void AddSmokeFromSources(float dt)
        {
            compute.SetFloat("dt", dt);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.UpdateSmokeSources);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.UpdateVelocitySources);
        }

        /// <summary>
        /// Add buoyancy force to the fluid
        /// </summary>
        /// <param name="dt">Time difference between two simulation steps in seconds</param>
        public void AddBuoyancyForce(float dt)
        {
            compute.SetFloat("dt", dt);
            compute.SetVector("gravity", gravity);
            compute.SetFloat("smokeBuoyancyMultiplier", smokeBuoyancyMultiplier);
            compute.SetFloat("temperatureBuoyancyMultiplier", temperatureBuoyancyMultiplier);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.AddBuoyancyForce);
        }

        /// <summary>
        /// Calculate pressure values needed to remove divergence of fluid
        /// using the Gauss-Seidel method with SOR
        /// </summary>
        /// <param name="iterations">Total number of iterations of the pressure solver</param>
        /// <param name="dt">Time difference between two simulation steps in seconds</param>
        public void SolvePressure(int iterations, float dt)
        {
            compute.SetFloat("dt", dt);
            compute.SetFloat("density", density);
            compute.SetFloat("sor", sorMultiplier);

            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.EnforceSolidBoundaryConditions);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.PreparePressureSolver);
            for (int i = 0; i < iterations * 2; ++i)
            {
                compute.SetInt("solverPassIndex", i % 2);
                ComputeHelper.Dispatch(compute, (resolution.x * resolution.y + 1) / 2, ComputeKernel.RunPressureSolver);
            }
        }

        public void ApplyInflowBoundary()
        {
            compute.SetVector("inflowVelocity", inflowVelocity);
            compute.SetFloat("globalTime", Time.time);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.ApplyInflowBoundary);
        }

        public void UpdateVelocities(float dt)
        {
            compute.SetFloat("dt", dt);
            compute.SetFloat("density", density);
            compute.SetVector("inflowVelocity", inflowVelocity);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.UpdateVelocities);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.EnforceSolidBoundaryConditions);
        }

        public void ApplyForces(float dt)
        {
            compute.SetFloat("dt", dt);
            compute.SetVector("gravity", gravity);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.ApplyForces);
        }

        /// <summary>
        /// Set a specific velocity amount at a given position inside a circle in the Grid
        /// </summary>
        /// <param name="center">Coordinates where the velocity is set</param>
        /// <param name="radius">Radius of the circle where the velocity is set</param>
        /// <param name="velocity">The velocity to set</param>
        public void SetVelocityAtPosition(Vector2 center, float radius, Vector2 velocity)
        {
            compute.SetBool("inputShouldSetVelocity", true);
            compute.SetVector("inputVelocityPosition", center);
            compute.SetFloat("inputVelocityRadius", radius);
            compute.SetVector("inputVelocity", velocity);
        }

        /// <summary>
        /// Add a specific amount of smoke at a given position inside a circle in the Grid
        /// </summary>
        /// <param name="center">Coordinates where the smoke is added</param>
        /// <param name="radius">Radius of the circle where the smoke is added</param>
        /// <param name="amount">Amount of smoke to add</param>
        /// <param name="color">Smoke color</param>
        /// <param name="temperature">Smoke temperature in K</param>
        public void AddSmokeAtPosition(Vector2 center, float radius, float amount, Color color, float temperature)
        {
            compute.SetBool("inputShouldAddSmoke", true);
            compute.SetVector("inputSmokePosition", center);
            compute.SetFloat("inputSmokeRadius", radius);
            compute.SetFloat("inputSmokeAmount", amount);
            compute.SetVector("inputSmokeColor", color);
            compute.SetFloat("inputSmokeTemperature", temperature);
        }

        /// <summary>
        /// Set all velocity values to 0
        /// </summary>
        public void ClearVelocities()
        {
            compute.SetBool("inputShouldClearVelocity", true);
        }

        /// <summary>
        /// Handle user input
        /// </summary>
        public void HandleInput()
        {
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.HandleInput);
            compute.SetBool("inputShouldSetVelocity", false);
            compute.SetBool("inputShouldClearVelocity", false);
            compute.SetBool("inputShouldAddSmoke", false);
        }

        public void UpdateObstacles()
        {
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.ClearObstacles);
            int count = obstacles.Length;

            // Update compute shader settings
            compute.SetInt("obstacleCount", count);
            compute.SetBool("closeLeftEdge", closeLeftEdge);
            compute.SetBool("closeBottomEdge", closeBottomEdge);
            compute.SetBool("closeRightEdge", closeRightEdge);
            compute.SetBool("closeTopEdge", closeTopEdge);

            int vertexCount = 0;
            int triangleCount = 0;
            Array.ForEach(obstacles, obstacle =>
            {
                vertexCount += obstacle.GetMeshVertexCount;
                triangleCount += obstacle.GetMeshTriangleCount;
            });

            // One element is added to avoid creating an empty buffer
            ComputeHelper.CreateStructuredBuffer<FluidObstacle.ObstacleData>(ref obstacleData, count + 1,
                                                                             mode: ComputeBufferMode.SubUpdates);
            ComputeHelper.CreateStructuredBuffer<FluidObstacle.MeshDataIndex>(ref obstacleIndices, count + 2,
                                                                              mode: ComputeBufferMode.SubUpdates);
            ComputeHelper.CreateStructuredBuffer<Vector2>(ref obstacleVertices, vertexCount + 1);
            ComputeHelper.CreateStructuredBuffer<int>(ref obstacleTriangles, triangleCount + 1);

            ComputeHelper.SetBuffer(compute, obstacleData, "obstacleData", computeKernels);
            ComputeHelper.SetBuffer(compute, obstacleIndices, "obstacleIndices", computeKernels);
            ComputeHelper.SetBuffer(compute, obstacleVertices, "obstacleVertices", computeKernels);
            ComputeHelper.SetBuffer(compute, obstacleTriangles, "obstacleTriangles", computeKernels);

            var data = obstacleData.BeginWrite<FluidObstacle.ObstacleData>(0, count);
            var indices = obstacleIndices.BeginWrite<FluidObstacle.MeshDataIndex>(0, count + 1);

            int vertexIndex = 0;
            int triangleIndex = 0;

            Vector2 halfGridOffset = new Vector2(resolution.x - 1, resolution.y - 1) * 0.5f;
            float invCellSize = cellSize > 0f ? 1f / cellSize : 1f;

            for (int i = 0; i < count; ++i)
            {
                data[i] = obstacles[i].GetObstacleData();
                FluidObstacle.MeshData meshData = obstacles[i].GetMeshData();

                // Set the index of the first vertex and triangle ID of the current obstacle
                indices[i] = new FluidObstacle.MeshDataIndex { vertex = vertexIndex, triangle = triangleIndex };

                int vertexLength = meshData.vertices.Length;
                int triangleLength = meshData.triangles.Length;
                for(int v = 0; v < vertexLength; ++v){
                  meshData.vertices[v] = meshData.vertices[v] * invCellSize + halfGridOffset;
                }
                obstacleVertices.SetData(meshData.vertices, 0, vertexIndex, vertexLength);
                obstacleTriangles.SetData(meshData.triangles, 0, triangleIndex, triangleLength);

                vertexIndex += vertexLength;
                triangleIndex += triangleLength;
            }

            indices[count] = new FluidObstacle.MeshDataIndex { vertex = vertexIndex, triangle = triangleIndex };
            obstacleData.EndWrite<FluidObstacle.ObstacleData>(count);
            obstacleIndices.EndWrite<FluidObstacle.MeshDataIndex>(count + 1);

            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.UpdateObstacles);
            ComputeHelper.Dispatch(compute, resolution.x, resolution.y, ComputeKernel.UpdateObstacleEdges);
        }

        public void ReleaseTextures()
        {
            ComputeHelper.Release(pressureSolverData, obstacleData, obstacleIndices, obstacleVertices, obstacleTriangles, p2gCenterData,
                                  p2gEdgeDataX, p2gEdgeDataY, p2gReductionStart, p2gReductionEnd);
            ComputeHelper.Release(debugMap, cellType, velocityMap, velocityMapAdvected, pressureMap, smokeMap,
                                  smokeMapAdvected, edgeMassMap, edgeMomentumMap);
        }
    }
}
