#include <Wire.h>
#include <math.h>

// ============================================================
//                    MPU6050
// ============================================================

#define MPU_ADDR     0x68
#define MPU_GYRO_Z   0x47

// ============================================================
//                    INPUT PINS
// ============================================================

// FSR pedals
#define ACCELERATOR A0
#define BRAKE       A1

// Joystick 1
#define JOY1_X      A2
#define JOY1_Y      A3

// MPU6050
#define MPU_SDA     A4
#define MPU_SCL     A5

// Joystick 2
#define JOY2_X      A6
#define JOY2_Y      A7

// ============================================================
//                    BUTTONS / SWITCHES
// ============================================================

#define STEERING_RESET   2
#define TRACKMANIA_MODE  3
#define ATS_MODE         4
#define FORZA_BUTTON     5
#define FUTURE_BUTTON    6

// Onboard LED (pin 13 on a Nano/Uno).
// Lit while the gyro is calibrating.
#define STATUS_LED       13

// ============================================================
//                    IBUS SETTINGS
// ============================================================

#define IBUS_BAUD       115200
#define IBUS_COMMAND    0x40

// 9 channels:
//
// 4 bytes overhead
// + 9 × 2 bytes
// = 22 bytes
//
// 22 decimal = 0x16
//
#define IBUS_LENGTH     0x16

#define CHANNEL_COUNT   9

uint16_t channels[CHANNEL_COUNT];

// ============================================================
//                    STEERING SETTINGS
// ============================================================

// Current accumulated steering angle
float steeringAngle = 0.0;

// Gyroscope stationary bias
float gyroZOffset = 0.0;

// Timing
unsigned long lastGyroTime = 0;

// ============================================================
//                    GAME STEERING LIMITS
// ============================================================

// ATS
// 900 degrees total
// -450° to +450°
const float ATS_LIMIT = 450.0;

// Trackmania
// 360 degrees total
// -90° to +90°
const float TRACKMANIA_LIMIT = 90.0;

// Forza
// 540 degrees total
// -270° to +270°
const float FORZA_LIMIT = 270.0;

// Future game
// 720 degrees total
// -360° to +360°
const float FUTURE_LIMIT = 360.0;

// ============================================================
//                    MPU6050 GYRO
// ============================================================

// MPU6050 ±250°/second range
//
// 131 raw units = 1°/second
//
const float GYRO_SCALE = 131.0;

// Small noise deadzone
//
// After the bias has been removed, only noise and very slow
// movement remain.
//
// 30 raw units ≈ 0.23°/second.
//
// Keep this small so slow steering is not ignored.
//
const float GYRO_DEADZONE = 30.0;

// ============================================================
//                    STEERING SMOOTHING
// ============================================================

const float STEERING_SMOOTHING = 0.18;

float filteredSteering = 32768.0;

// ============================================================
//                    AUTOMATIC BIAS CORRECTION
// ============================================================
//
// The gyro bias is the raw value the MPU6050 reports while the
// wheel is standing still. It is NOT constant: it changes as the
// chip warms up. The steering angle is calculated by integrating
// the gyro rate, so a wrong bias looks like a real, very slow
// rotation - the virtual wheel slowly turns by itself (drift).
//
// The previous code decided "is the wheel stationary?" by checking
// |raw - gyroZOffset|. That only works while gyroZOffset is still
// close to the truth. Once the true bias has moved away from the
// stored value, that test can never pass again, so the offset is
// never corrected and the drift never stops.
//
// The check below is different: it looks at how STEADY the recent
// raw readings are, not at how close they are to the stored
// offset. If the readings are not changing, the wheel is
// stationary no matter how far the true bias has drifted. The
// average of those steady readings then becomes the new bias.

// Number of raw readings used for the steadiness check.
// At the ~10 ms loop rate this is about a 0.4 second window.
//
#define BIAS_WINDOW_SIZE 40

int16_t biasWindow[BIAS_WINDOW_SIZE];
int biasWindowIndex = 0;
int biasWindowCount = 0;

// The wheel is considered stationary when the standard deviation
// of the readings in the window is below this value.
//
// 25 raw units ≈ 0.19°/second.
//
// Normal steering changes the raw reading far more than this over
// one window, so it is ignored. If your sensor is noisy and the
// bias is never learned, raise this a little (e.g. 35). If slow
// hand movements are ever cancelled, lower it.
//
const float BIAS_STABLE_STD_DEV = 25.0;

// How long the wheel must remain steady before the bias is
// allowed to change. This prevents a short pause between two
// fast steering movements from being learned as bias.
//
const unsigned long BIAS_STABLE_TIME = 800;

// How strongly the bias follows the steady average. The update is
// applied once every BIAS_UPDATE_INTERVAL milliseconds.
//
const float BIAS_LEARNING_RATE = 0.30;

// Minimum time between two bias corrections.
//
const unsigned long BIAS_UPDATE_INTERVAL = 150;

// Steadiness timer.
unsigned long stationaryStart = 0;
bool stationaryTimerRunning = false;
unsigned long lastBiasUpdate = 0;

// ============================================================
//                    SHIFT SETTINGS
// ============================================================

// Joystick 1 Y pushed DOWN = downshift
const int DOWN_SHIFT_THRESHOLD = 300;
const int DOWN_SHIFT_RELEASE   = 420;

// Joystick 2 Y pushed UP = upshift
const int UP_SHIFT_THRESHOLD = 700;
const int UP_SHIFT_RELEASE   = 580;

bool downshiftReady = true;
bool upshiftReady = true;

// ============================================================
//                    MPU6050 SETUP
// ============================================================

bool setupMPU() {

  // Wake MPU6050
  Wire.beginTransmission(MPU_ADDR);

  Wire.write(0x6B);
  Wire.write(0x00);

  byte result = Wire.endTransmission();

  if (result != 0) {
    return false;
  }

  delay(100);

  // Set gyro range to ±250°/second
  //
  // Register 0x1B
  // Value 0x00 = ±250°/s
  //
  Wire.beginTransmission(MPU_ADDR);

  Wire.write(0x1B);
  Wire.write(0x00);

  result = Wire.endTransmission();

  if (result != 0) {
    return false;
  }

  delay(50);

  // ----------------------------------------------------------
  // Low-pass filter
  //
  // Register 0x1A
  // 0x03 = 44 Hz accelerometer / 42 Hz gyro
  //
  // This removes high-frequency noise so the drift detector
  // does not mistake noise for real movement.
  // ----------------------------------------------------------
  Wire.beginTransmission(MPU_ADDR);

  Wire.write(0x1A);
  Wire.write(0x03);

  result = Wire.endTransmission();

  if (result != 0) {
    return false;
  }

  delay(10);

  // ----------------------------------------------------------
  // Sample rate
  //
  // Register 0x19
  // 1 kHz / (1 + 4) = 200 Hz
  // ----------------------------------------------------------
  Wire.beginTransmission(MPU_ADDR);

  Wire.write(0x19);
  Wire.write(0x04);

  result = Wire.endTransmission();

  if (result != 0) {
    return false;
  }

  delay(10);

  return true;
}

// ============================================================
//                    READ GYRO Z
// ============================================================

// Read the gyro Z axis.
//
// Returns false if the MPU6050 did not answer. This is important:
// the old version returned 0 on an I2C error, and a "0" reading
// looks like a large real rotation. Because the angle is
// integrated, a few failed reads would throw the steering off.
//
bool readGyroZ(int16_t &value) {

  // Try a few times so a single bus glitch is ignored.
  for (int attempt = 0; attempt < 3; attempt++) {

    Wire.beginTransmission(MPU_ADDR);

    // Gyro Z high byte register
    Wire.write(MPU_GYRO_Z);

    byte result = Wire.endTransmission(false);

    if (result != 0) {

      delayMicroseconds(200);
      continue;
    }

    if (Wire.requestFrom(MPU_ADDR, 2) != 2) {

      delayMicroseconds(200);
      continue;
    }

    if (Wire.available() < 2) {

      delayMicroseconds(200);
      continue;
    }

    int16_t highByte = Wire.read();
    int16_t lowByte  = Wire.read();

    value = (highByte << 8) | lowByte;

    return true;
  }

  return false;
}

// ============================================================
//                    STARTUP GYRO CALIBRATION
// ============================================================

void calibrateGyro() {

  // Give MPU6050 time to settle
  delay(1000);

  long total = 0;

  // More samples than the previous version
  const int samples = 2000;

  int goodSamples = 0;
  int attempts = 0;

  // Only average readings that were actually received. A failed
  // I2C read must not be treated as a gyro value of zero.
  //
  while (
    goodSamples < samples &&
    attempts < samples * 4
  ) {

    int16_t value;

    if (readGyroZ(value)) {

      total += value;
      goodSamples++;
    }

    delay(2);
    attempts++;
  }

  // Calculate average stationary bias
  if (goodSamples > 0) {

    gyroZOffset =
      (float)total / (float)goodSamples;
  }

  // Start steering centered
  steeringAngle = 0.0;

  filteredSteering = 32768.0;

  // Reset stationary timer
  stationaryStart = 0;
  stationaryTimerRunning = false;
  lastBiasUpdate = 0;

  biasWindowIndex = 0;
  biasWindowCount = 0;

  lastGyroTime = micros();
}

// ============================================================
//                    GAME PROFILE
// ============================================================

float getSteeringLimit() {

  // ATS switch ON
  if (digitalRead(ATS_MODE) == LOW) {

    return ATS_LIMIT;
  }

  // Trackmania switch ON
  if (digitalRead(TRACKMANIA_MODE) == LOW) {

    return TRACKMANIA_LIMIT;
  }

  // If neither switch is ON,
  // use Forza profile.
  //
  return FORZA_LIMIT;
}

// ============================================================
//                    AUTOMATIC GYRO BIAS LEARNING
// ============================================================

void pushBiasSample(int16_t raw) {

  biasWindow[biasWindowIndex] = raw;

  biasWindowIndex =
    (biasWindowIndex + 1) % BIAS_WINDOW_SIZE;

  if (biasWindowCount < BIAS_WINDOW_SIZE) {

    biasWindowCount++;
  }
}

// Fill mean and stdDev from the latest raw readings.
// Returns false until the window is full.
//
bool getBiasWindowStats(float &mean, float &stdDev) {

  if (biasWindowCount < BIAS_WINDOW_SIZE) {

    return false;
  }

  float sum = 0.0;

  for (int i = 0; i < BIAS_WINDOW_SIZE; i++) {

    sum += biasWindow[i];
  }

  mean = sum / (float)BIAS_WINDOW_SIZE;

  float variance = 0.0;

  for (int i = 0; i < BIAS_WINDOW_SIZE; i++) {

    float d = biasWindow[i] - mean;

    variance += d * d;
  }

  variance /= (float)BIAS_WINDOW_SIZE;

  stdDev = sqrt(variance);

  return true;
}

bool updateGyroBias(float rawGyro) {

  pushBiasSample((int16_t)rawGyro);

  float mean;
  float stdDev;

  if (
    !getBiasWindowStats(mean, stdDev)
  ) {

    // Not enough samples yet.
    return false;
  }

  // Is the raw signal steady? This does NOT use gyroZOffset,
  // so a stale/wrong offset can always be corrected.
  //
  bool steady =
    (stdDev < BIAS_STABLE_STD_DEV);

  if (!steady) {

    // Real movement (or too much noise to trust).
    //
    // Do NOT learn the bias.
    //
    stationaryTimerRunning = false;

    return false;
  }

  if (!stationaryTimerRunning) {

    stationaryStart = millis();

    stationaryTimerRunning = true;
  }

  // Has the wheel remained steady long enough?
  if (
    millis() - stationaryStart
    < BIAS_STABLE_TIME
  ) {

    return true;
  }

  // Limit the correction rate.
  if (
    millis() - lastBiasUpdate
    < BIAS_UPDATE_INTERVAL
  ) {

    return true;
  }

  lastBiasUpdate = millis();

  // Pull the stored bias toward the average of the steady
  // window. Using the window average instead of one noisy
  // reading keeps the bias clean.
  //
  gyroZOffset +=
    (mean - gyroZOffset)
    * BIAS_LEARNING_RATE;

  return true;
}

// ============================================================
//                    STEERING UPDATE
// ============================================================

uint16_t updateSteering() {

  // Read raw gyro
  int16_t rawGyro;

  if (!readGyroZ(rawGyro)) {

    // No valid reading from the MPU6050 (I2C glitch).
    //
    // Keep the last steering value instead of integrating a
    // fake reading. Also update the timing reference so that
    // the first good sample after the glitch does not produce
    // a large dt (and a visible steering jump).
    //
    lastGyroTime = micros();

    return (uint16_t)filteredSteering;
  }

  // ----------------------------------------------------------
  // Automatically update gyro bias
  // ----------------------------------------------------------

  bool wheelSteady =
    updateGyroBias(
      (float)rawGyro
    );

  // ----------------------------------------------------------
  // Remove gyro bias
  // ----------------------------------------------------------

  float gyro =
    (float)rawGyro - gyroZOffset;

  // ----------------------------------------------------------
  // Small noise deadzone
  // ----------------------------------------------------------

  if (fabs(gyro) < GYRO_DEADZONE) {

    gyro = 0.0;
  }

  // ----------------------------------------------------------
  // Do not integrate while the wheel is standing still.
  //
  // Even after the bias is learned, a tiny residual error will
  // slowly rotate the virtual wheel if it is integrated forever.
  // When the raw readings are steady, the wheel is not being
  // turned, so freezing the angle here removes that drift
  // completely. As soon as the wheel actually moves, the window
  // becomes unsteady and integration resumes automatically.
  // ----------------------------------------------------------

  if (wheelSteady) {

    gyro = 0.0;
  }

  // ----------------------------------------------------------
  // Calculate elapsed time
  // ----------------------------------------------------------

  unsigned long now =
    micros();

  float dt =
    (now - lastGyroTime)
    / 1000000.0;

  lastGyroTime = now;

  // Protect against abnormal timing
  if (
    dt <= 0.0 ||
    dt > 0.1
  ) {

    dt = 0.01;
  }

  // ----------------------------------------------------------
  // Convert gyro reading to degrees/second
  // ----------------------------------------------------------

  float degreesPerSecond =
    gyro / GYRO_SCALE;

  // ----------------------------------------------------------
  // Integrate angular velocity
  //
  // degrees/second × seconds
  // = degrees
  // ----------------------------------------------------------

  steeringAngle +=
    degreesPerSecond * dt;

  // ----------------------------------------------------------
  // Manual steering reset button
  // ----------------------------------------------------------

  if (
    digitalRead(STEERING_RESET)
    == LOW
  ) {

    steeringAngle = 0.0;

    // Immediately reset output
    filteredSteering = 32768.0;

    // If the wheel is standing still, take the average of the
    // steady window as the new bias.
    //
    // Never do this while it is moving, otherwise the turn rate
    // would be stored as bias and the wheel would start turning
    // on its own afterwards.
    //
    float mean;
    float stdDev;

    if (
      getBiasWindowStats(mean, stdDev) &&
      stdDev < BIAS_STABLE_STD_DEV
    ) {

      gyroZOffset = mean;
    }

    // Keep the steadiness window: it is still valid, and keeping
    // it lets the "do not integrate while steady" check stay
    // active right after the reset.
    //
    stationaryTimerRunning = false;
    lastBiasUpdate = 0;
  }

  // ----------------------------------------------------------
  // Get current game steering limit
  // ----------------------------------------------------------

  float limit =
    getSteeringLimit();

  // ----------------------------------------------------------
  // Do NOT clamp steeringAngle itself.
  //
  // steeringAngle is the true integrated wheel position. If it
  // is clamped here, every degree the physical wheel is turned
  // past the game's lock-to-lock limit is permanently lost. When
  // the wheel is then brought back to centre, the virtual wheel
  // stays offset - this is the "gyro offset" that never goes
  // away until the reset button is pressed.
  //
  // Only the OUTPUT is clamped below, so the game still sees the
  // correct lock-to-lock range but the wheel can be returned to
  // centre without an offset.
  // ----------------------------------------------------------

  // ----------------------------------------------------------
  // Convert angle to 0–1
  //
  // -limit = 0
  // 0      = 0.5
  // +limit = 1
  // ----------------------------------------------------------

  float normalized =
    (steeringAngle + limit)
    /
    (2.0 * limit);

  normalized =
    constrain(
      normalized,
      0.0,
      1.0
    );

  // ----------------------------------------------------------
  // Convert to IBUS
  //
  // 0° center = approximately 32768
  // ----------------------------------------------------------

  uint16_t target =
    (uint16_t)(
      normalized * 65535.0
    );

  // ----------------------------------------------------------
  // Smooth steering output
  // ----------------------------------------------------------

  filteredSteering +=
    (
      (float)target
      -
      filteredSteering
    )
    * STEERING_SMOOTHING;

  return (uint16_t)filteredSteering;
}

// ============================================================
//                    ANALOG → IBUS
// ============================================================

uint16_t analogToIBUS(int value) {

  value =
    constrain(
      value,
      0,
      1023
    );

  return map(
    value,
    0,
    1023,
    0,
    65535
  );
}

// ============================================================
//                    DOWNSHIFT
// ============================================================
//
// Joystick 1 Y pushed DOWN
//
// CH8 = Button 1
//
// ============================================================

void updateDownshift(int joy1Y) {

  // Trigger downshift
  if (
    joy1Y < DOWN_SHIFT_THRESHOLD &&
    downshiftReady
  ) {

    channels[7] = 65535;

    downshiftReady = false;
  }

  // Release after joystick returns
  if (
    joy1Y > DOWN_SHIFT_RELEASE
  ) {

    channels[7] = 0;

    downshiftReady = true;
  }
}

// ============================================================
//                    UPSHIFT
// ============================================================
//
// Joystick 2 Y pushed UP
//
// CH9 = Button 2
//
// ============================================================

void updateUpshift(int joy2Y) {

  // Trigger upshift
  if (
    joy2Y > UP_SHIFT_THRESHOLD &&
    upshiftReady
  ) {

    channels[8] = 65535;

    upshiftReady = false;
  }

  // Release after joystick returns
  if (
    joy2Y < UP_SHIFT_RELEASE
  ) {

    channels[8] = 0;

    upshiftReady = true;
  }
}

// ============================================================
//                    SEND IBUS
// ============================================================

void sendIBUS() {

  byte frame[22];

  // ----------------------------------------------------------
  // Header
  // ----------------------------------------------------------

  frame[0] = IBUS_LENGTH;     // 0x16 = 22 bytes
  frame[1] = IBUS_COMMAND;    // 0x40

  // ----------------------------------------------------------
  // Channel data
  // ----------------------------------------------------------

  for (
    int i = 0;
    i < CHANNEL_COUNT;
    i++
  ) {

    // Low byte
    frame[2 + i * 2] =
      channels[i] & 0xFF;

    // High byte
    frame[3 + i * 2] =
      (channels[i] >> 8) & 0xFF;
  }

  // ----------------------------------------------------------
  // IBUS checksum
  // ----------------------------------------------------------

  uint16_t checksum = 0xFFFF;

  for (
    int i = 0;
    i < 20;
    i++
  ) {

    checksum -= frame[i];
  }

  // Checksum low byte
  frame[20] =
    checksum & 0xFF;

  // Checksum high byte
  frame[21] =
    checksum >> 8;

  // ----------------------------------------------------------
  // Send complete 22-byte frame
  // ----------------------------------------------------------

  Serial.write(
    frame,
    22
  );
}

// ============================================================
//                    SETUP
// ============================================================

void setup() {

  // ----------------------------------------------------------
  // Serial for IBUS
  // ----------------------------------------------------------

  Serial.begin(
    IBUS_BAUD
  );

  // ----------------------------------------------------------
  // I2C
  // ----------------------------------------------------------

  Wire.begin();

  // ----------------------------------------------------------
  // Status LED
  // ----------------------------------------------------------

  pinMode(
    STATUS_LED,
    OUTPUT
  );

  digitalWrite(
    STATUS_LED,
    LOW
  );

  // ----------------------------------------------------------
  // Buttons / switches
  // ----------------------------------------------------------

  pinMode(
    STEERING_RESET,
    INPUT_PULLUP
  );

  pinMode(
    TRACKMANIA_MODE,
    INPUT_PULLUP
  );

  pinMode(
    ATS_MODE,
    INPUT_PULLUP
  );

  pinMode(
    FORZA_BUTTON,
    INPUT_PULLUP
  );

  pinMode(
    FUTURE_BUTTON,
    INPUT_PULLUP
  );

  // ----------------------------------------------------------
  // Allow hardware to settle
  // ----------------------------------------------------------

  delay(500);

  // ----------------------------------------------------------
  // Initialize MPU6050
  // ----------------------------------------------------------

  if (!setupMPU()) {

    // Stop if MPU6050 cannot communicate.
    // Blink the onboard LED so this is visible without Serial.
    while (true) {

      digitalWrite(STATUS_LED, HIGH);
      delay(250);

      digitalWrite(STATUS_LED, LOW);
      delay(250);
    }
  }

  // ----------------------------------------------------------
  // Calibrate gyro
  //
  // IMPORTANT:
  // DO NOT TOUCH THE WHEEL DURING THIS TIME.
  //
  // Calibration takes approximately 5 seconds.
  //
  // The onboard LED (pin 13) is ON while calibration is
  // running. Wait until it turns OFF before using the wheel.
  // ----------------------------------------------------------

  digitalWrite(STATUS_LED, HIGH);

  calibrateGyro();

  digitalWrite(STATUS_LED, LOW);

  // ----------------------------------------------------------
  // Initialize all channels
  // ----------------------------------------------------------

  for (
    int i = 0;
    i < CHANNEL_COUNT;
    i++
  ) {

    channels[i] = 32768;
  }

  // Buttons released
  channels[7] = 0;
  channels[8] = 0;

  // ----------------------------------------------------------
  // Start timing
  // ----------------------------------------------------------

  lastGyroTime = micros();
}

// ============================================================
//                    MAIN LOOP
// ============================================================

void loop() {

  // ==========================================================
  // CH1 = STEERING
  // ==========================================================

  channels[0] =
    updateSteering();

  // ==========================================================
  // CH2 = ACCELERATOR
  // ==========================================================

  int accelerator =
    analogRead(
      ACCELERATOR
    );

  channels[1] =
    analogToIBUS(
      accelerator
    );

  // ==========================================================
  // CH3 = BRAKE
  // ==========================================================

  int brake =
    analogRead(
      BRAKE
    );

  channels[2] =
    analogToIBUS(
      brake
    );

  // ==========================================================
  // JOYSTICK 1
  // ==========================================================

  // CH4 = Joystick 1 X
  int joy1X =
    analogRead(
      JOY1_X
    );

  // CH5 = Joystick 1 Y
  int joy1Y =
    analogRead(
      JOY1_Y
    );

  channels[3] =
    analogToIBUS(
      joy1X
    );

  channels[4] =
    analogToIBUS(
      joy1Y
    );

  // ==========================================================
  // JOYSTICK 2
  // ==========================================================

  // CH6 = Joystick 2 X
  int joy2X =
    analogRead(
      JOY2_X
    );

  // CH7 = Joystick 2 Y
  int joy2Y =
    analogRead(
      JOY2_Y
    );

  channels[5] =
    analogToIBUS(
      joy2X
    );

  channels[6] =
    analogToIBUS(
      joy2Y
    );

  // ==========================================================
  // SHIFTING
  // ==========================================================

  // CH8 = Downshift
  updateDownshift(
    joy1Y
  );

  // CH9 = Upshift
  updateUpshift(
    joy2Y
  );

  // ==========================================================
  // SEND IBUS
  // ==========================================================

  sendIBUS();

  // Approximately 100 Hz loop
  delay(10);
}